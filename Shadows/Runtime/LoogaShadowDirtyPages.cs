using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace LoogaSoft.Shadows
{
    /// <summary>
    /// The dirty shadow pages of one camera's clipmap levels, for the GPU caster scene. Pages use global page
    /// coordinates (128 x 128 texels), as the page table. A page is dirty when a change of the caster scene touches it,
    /// when it enters the level window, or when the level key changes (texel size, light rotation, depth mapping).
    /// The tracker reads the scene's change log and marks the pages with a Burst job. The owner cleans a level after
    /// it drew the level's dirty pages.
    /// </summary>
    public sealed class LoogaShadowDirtyPages : IDisposable
    {
        /// <summary>The maximum number of levels.</summary>
        public const int LevelCount = LoogaShadowPageStatistics.LevelCount;

        // The dirty bits use a ring of RingSize x RingSize pages per level, indexed by global page modulo RingSize.
        // A level window holds at most RingSize pages per axis, so no two window pages share a bit.
        private const int RingSize = 32;
        private const int LevelVectors = 3;

        private struct LevelState
        {
            public bool Valid;
            public float TexelSize;
            public Quaternion LightRotation;
            public Vector4 DepthRow;
            public Vector4 WorldToTexelX;
            public Vector4 WorldToTexelY;
            public Vector2Int FirstPage;
            public int WindowPages;
        }

        private readonly LoogaShadowCasterScene _scene;
        private readonly LevelState[] _levels = new LevelState[LevelCount];
        private NativeArray<uint> _ring;
        private NativeArray<float4> _levelData;

        /// <summary>Creates a tracker for a scene. All pages start dirty.</summary>
        public LoogaShadowDirtyPages(LoogaShadowCasterScene scene)
        {
            _scene = scene ?? throw new ArgumentNullException(nameof(scene));
            _ring = new NativeArray<uint>(LevelCount * RingSize, Allocator.Persistent);
            _levelData = new NativeArray<float4>(LevelCount * LevelVectors, Allocator.Persistent);
            Sequence = scene.ChangeSequence;
            scene.Register(this);
        }

        /// <summary>The scene change sequence that the tracker has read.</summary>
        public long Sequence { get; private set; }

        /// <summary>
        /// Sets a level for this frame. A changed key marks the whole window. A moved window marks the pages that
        /// enter it.
        /// </summary>
        /// <param name="level">The clipmap level.</param>
        /// <param name="texelSize">The world size of one texel.</param>
        /// <param name="lightRotation">The light rotation of the level.</param>
        /// <param name="depthRow">The row of the world-to-shadow transform that gives the stored depth.</param>
        /// <param name="worldToTexelX">World position to global level texel x.</param>
        /// <param name="worldToTexelY">World position to global level texel y.</param>
        /// <param name="firstPage">The first page of the window, in global page coordinates.</param>
        /// <param name="windowPages">The window size in pages, up to 32.</param>
        public void SetLevel(int level, float texelSize, Quaternion lightRotation, Vector4 depthRow, Vector4 worldToTexelX,
            Vector4 worldToTexelY, Vector2Int firstPage, int windowPages)
        {
            windowPages = Mathf.Clamp(windowPages, 1, RingSize);
            LevelState previous = _levels[level];
            bool sameKey = previous.Valid && previous.TexelSize == texelSize &&
                previous.LightRotation.Equals(lightRotation) && previous.DepthRow.Equals(depthRow);
            _levels[level] = new LevelState
            {
                Valid = true,
                TexelSize = texelSize,
                LightRotation = lightRotation,
                DepthRow = depthRow,
                WorldToTexelX = worldToTexelX,
                WorldToTexelY = worldToTexelY,
                FirstPage = firstPage,
                WindowPages = windowPages
            };
            _levelData[level * LevelVectors + 0] = worldToTexelX;
            _levelData[level * LevelVectors + 1] = worldToTexelY;
            _levelData[level * LevelVectors + 2] = new float4(firstPage.x, firstPage.y, windowPages, 1f);
            for (int pageY = firstPage.y; pageY < firstPage.y + windowPages; pageY++)
            {
                for (int pageX = firstPage.x; pageX < firstPage.x + windowPages; pageX++)
                {
                    bool kept = sameKey &&
                        pageX >= previous.FirstPage.x && pageX < previous.FirstPage.x + previous.WindowPages &&
                        pageY >= previous.FirstPage.y && pageY < previous.FirstPage.y + previous.WindowPages;
                    if (!kept)
                    {
                        SetBit(level, pageX, pageY);
                    }
                }
            }
        }

        /// <summary>Removes a level. The level is dirty again when it comes back.</summary>
        public void ClearLevel(int level)
        {
            _levels[level] = default;
            _levelData[level * LevelVectors + 2] = float4.zero;
        }

        /// <summary>
        /// Marks the pages under the scene changes since the last update. Call after the levels are set.
        /// </summary>
        public void Update()
        {
            if (!_scene.TryGetChanges(Sequence, out NativeArray<float4> changes))
            {
                // The log no longer holds the changes: every page of every level is dirty.
                for (int level = 0; level < LevelCount; level++)
                {
                    MarkAll(level);
                }
            }
            else if (changes.Length > 0)
            {
                new MarkPagesJob { Changes = changes, Levels = _levelData, Ring = _ring }.Run();
            }

            Sequence = _scene.ChangeSequence;
        }

        /// <summary>Marks every window page of a level.</summary>
        public void MarkAll(int level)
        {
            LevelState state = _levels[level];
            if (!state.Valid)
                return;

            for (int pageY = state.FirstPage.y; pageY < state.FirstPage.y + state.WindowPages; pageY++)
            {
                for (int pageX = state.FirstPage.x; pageX < state.FirstPage.x + state.WindowPages; pageX++)
                {
                    SetBit(level, pageX, pageY);
                }
            }
        }

        /// <summary>Cleans the window pages of a level, after the level drew its dirty pages.</summary>
        public void Clean(int level)
        {
            LevelState state = _levels[level];
            if (!state.Valid)
                return;

            for (int pageY = state.FirstPage.y; pageY < state.FirstPage.y + state.WindowPages; pageY++)
            {
                for (int pageX = state.FirstPage.x; pageX < state.FirstPage.x + state.WindowPages; pageX++)
                {
                    _ring[level * RingSize + (pageY & (RingSize - 1))] &= ~(1u << (pageX & (RingSize - 1)));
                }
            }
        }

        /// <summary>
        /// Writes the dirty pages of a level window: one row per window page row, bit = window page column. Returns
        /// the number of dirty pages.
        /// </summary>
        public int GetWindowRows(int level, Span<uint> rows)
        {
            rows.Clear();
            LevelState state = _levels[level];
            if (!state.Valid)
                return 0;

            int dirty = 0;
            int shift = state.FirstPage.x & (RingSize - 1);
            uint windowMask = state.WindowPages >= 32 ? uint.MaxValue : (1u << state.WindowPages) - 1u;
            for (int row = 0; row < state.WindowPages && row < rows.Length; row++)
            {
                uint ring = _ring[level * RingSize + ((state.FirstPage.y + row) & (RingSize - 1))];
                uint local = (shift == 0 ? ring : (ring >> shift) | (ring << (RingSize - shift))) & windowMask;
                rows[row] = local;
                dirty += math.countbits(local);
            }

            return dirty;
        }

        /// <summary>True when the global page of a level is dirty.</summary>
        public bool IsDirty(int level, Vector2Int page)
        {
            return (_ring[level * RingSize + (page.y & (RingSize - 1))] >> (page.x & (RingSize - 1)) & 1u) != 0;
        }

        /// <summary>Unregisters the tracker from its scene and releases its memory.</summary>
        public void Dispose()
        {
            _scene.Unregister(this);
            if (_ring.IsCreated)
            {
                _ring.Dispose();
            }
            if (_levelData.IsCreated)
            {
                _levelData.Dispose();
            }
        }

        private void SetBit(int level, int pageX, int pageY)
        {
            _ring[level * RingSize + (pageY & (RingSize - 1))] |= 1u << (pageX & (RingSize - 1));
        }

        [BurstCompile]
        private struct MarkPagesJob : IJob
        {
            [ReadOnly] public NativeArray<float4> Changes;
            [ReadOnly] public NativeArray<float4> Levels;
            public NativeArray<uint> Ring;

            public void Execute()
            {
                for (int change = 0; change < Changes.Length; change += 4)
                {
                    for (int level = 0; level < LevelCount; level++)
                    {
                        float4 info = Levels[level * LevelVectors + 2];
                        if (info.w == 0f)
                            continue;

                        Mark(level, info, Changes[change].xyz, Changes[change + 1].xyz);
                        Mark(level, info, Changes[change + 2].xyz, Changes[change + 3].xyz);
                    }
                }
            }

            private void Mark(int level, float4 info, float3 boundsMin, float3 boundsMax)
            {
                if (math.any(boundsMin > boundsMax))
                    return;

                float4 rowX = Levels[level * LevelVectors + 0];
                float4 rowY = Levels[level * LevelVectors + 1];
                float3 center = (boundsMin + boundsMax) * 0.5f;
                float3 extent = (boundsMax - boundsMin) * 0.5f;
                float2 texel = new(math.dot(rowX.xyz, center) + rowX.w, math.dot(rowY.xyz, center) + rowY.w);
                float2 reach = new(math.dot(math.abs(rowX.xyz), extent), math.dot(math.abs(rowY.xyz), extent));
                int2 windowFirst = new((int)info.x, (int)info.y);
                int2 windowLast = windowFirst + (int)info.z - 1;
                const float pageTexels = LoogaShadowPageStatistics.PageTexels;
                int2 first = math.max((int2)math.floor((texel - reach) / pageTexels), windowFirst);
                int2 last = math.min((int2)math.floor((texel + reach) / pageTexels), windowLast);
                for (int pageY = first.y; pageY <= last.y; pageY++)
                {
                    for (int pageX = first.x; pageX <= last.x; pageX++)
                    {
                        Ring[level * RingSize + (pageY & (RingSize - 1))] |= 1u << (pageX & (RingSize - 1));
                    }
                }
            }
        }
    }
}
