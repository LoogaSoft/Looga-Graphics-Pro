using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The pixel lists of the shading jobs of many materials (VgComputeShading.ManyMaterials.cs, LoogaVgClassify.compute _VgGroupLists).
    internal sealed partial class VgView
    {
        // The bits that only a voxel pixel has: the voxel in the pixel bins, and VG_SHADE_BIN_VOXEL in the shade bins.
        private const int PixelBinVoxelBits = 127 << 9;
        private const int ShadeBinVoxelBit = 1 << 11;
        private static readonly int GroupListsId = Shader.PropertyToID("_VgGroupLists");
        private static readonly int GroupListMapId = Shader.PropertyToID("_VgGroupListMap");
        private static readonly int GroupJobMapId = Shader.PropertyToID("_VgGroupJobMap");
        internal static readonly int GroupTableId = Shader.PropertyToID("_VgGroupTable");
        private static readonly int DeformedCountId = Shader.PropertyToID("_VgDeformedCount");
        private static readonly int BrickPlacesCountId = Shader.PropertyToID("_VgBrickPlacesCount");

        // The vertices and the bricks that the wind stores of this frame can hold (0 = the frame has no such store).
        private int _storedVertices;
        private int _storedBricks;
        // The shading groups of each job, or null (LoogaVgClassify.compute _VgGroupTable).
        private GraphicsBuffer _groupTable;
        private bool _groupLists;

        /// <summary>The list and the bin of each shading group of <see cref="SetGroupLists"/>, or null.</summary>
        internal GraphicsBuffer GroupTable => _groupTable;

        /// <summary>Call before the visibility passes of a frame: no wind is stored yet.</summary>
        internal void ResetStoredWind()
        {
            _storedVertices = 0;
            _storedBricks = 0;
        }

        /// <summary>
        /// The pixel lists of the next <see cref="RecordSharing"/> and <see cref="RecordPixelLists"/>.
        /// </summary>
        /// <param name="lists">The list of the voxel pixels of each material bin | the row of its values &lt;&lt; 8. Null: each bin has one list and its own job.</param>
        /// <param name="jobs">The jobs of each list: full | small shader &lt;&lt; 8 | 1 &lt;&lt; 16 for a list of voxel pixels.</param>
        /// <param name="shared">True when the lists come from the shade bins (<see cref="RecordSharing"/>).</param>
        internal void SetGroupLists(CommandBuffer cmd, int[] lists, int[] jobs, bool shared)
        {
            bool on = lists != null;
            _groupLists = on;
            SetInts(cmd, _classifyShader, GroupListsId, on ? 1 : 0, shared ? ShadeBinVoxelBit : PixelBinVoxelBits, _storedVertices,
                _storedBricks);
            if (!on) return;

            cmd.SetComputeIntParams(_classifyShader, GroupListMapId, lists);
            cmd.SetComputeIntParams(_classifyShader, GroupJobMapId, jobs);
        }

        // How much the wind stores were asked for, and the table of the shading groups. A dispatch needs a buffer also when it does not read it.
        private void BindGroupStores(CommandBuffer cmd, int pixels)
        {
            // Three words for each of the lists, one for each 64 pixels, and one for the last group of each list.
            int words = _groupLists ? VgScene.MaximumMaterialBins * 4 + pixels / 64 + 1 : 1;
            if (_groupTable == null || _groupTable.count < words)
            {
                _groupTable?.Release();
                _groupTable = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, 4) { name = "Looga VG Group Table" };
            }
            GraphicsBuffer vertices = _storedVertices > 0 ? _deformed : NoBrickPlaces();
            GraphicsBuffer bricks = _storedBricks > 0 ? _brickPlaces : NoBrickPlaces();
            cmd.SetComputeBufferParam(_classifyShader, _pixelListPrefixKernel, DeformedCountId, vertices);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListPrefixKernel, BrickPlacesCountId, bricks);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListPrefixKernel, GroupTableId, _groupTable);
            cmd.SetComputeBufferParam(_classifyShader, _pixelListScatterKernel, GroupTableId, _groupTable);
        }

        private void ReleaseGroupTable()
        {
            _groupTable?.Release();
            _groupTable = null;
        }
    }
}
