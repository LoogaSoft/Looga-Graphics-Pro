using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // The joint hierarchy traversal of several views (LoogaVgCull.compute VgSelectNodesViews). Each view of a joint
    // traversal records its own instance cull (RecordJointMainStart), then one traversal visits the hierarchy of the visible
    // instances of all views (RecordJointHierarchy), then each view selects its own candidate clusters and finishes its
    // lists (RecordJointMainEnd). The views keep their own tests and lists, so they select and draw the same clusters as
    // alone, with one dispatch for each hierarchy level instead of one for each level of each view (Unreal culls the nodes
    // of all virtual shadow map views in one traversal).
    internal sealed partial class VgView
    {
        /// <summary>The most views of one joint traversal (LoogaVgCull.compute VG_JOINT_VIEWS).</summary>
        public const int MaximumJointViews = 4;

        // The vectors of one view state (LoogaVgCull.compute VG_VIEW_STATE_VECTORS, VgLoadViewState).
        private const int ViewStateVectors = 17;
        // The joint candidate list: the bytes from the end of its header to the region of view 0, and the byte of the node
        // count (LoogaVgCull.compute VG_JOINT_CANDIDATE_EXTRA_BYTES, VG_JOINT_NODE_COUNT_BYTE).
        private const int JointCandidateExtraBytes = 16;
        // The joint candidate list grows in steps of these entries (2 MB).
        private const int CandidateStep = 1 << 18;

        private static readonly int ViewStatesId = Shader.PropertyToID("_VgViewStates");
        private static readonly int ViewCountId = Shader.PropertyToID("_VgViewCount");
        private static readonly int ViewDispatchId = Shader.PropertyToID("_VgViewDispatch");
        private static readonly int CandidateCountByteId = Shader.PropertyToID("_VgCandidateCountByte");
        private static readonly int CandidateEntryOffsetId = Shader.PropertyToID("_VgCandidateEntryOffset");
        private static readonly int CandidateJointId = Shader.PropertyToID("_VgCandidateJoint");
        private static readonly int ViewCandidateStartsId = Shader.PropertyToID("_VgViewCandidateStarts");
        private static readonly int ViewCandidateCapacitiesId = Shader.PropertyToID("_VgViewCandidateCapacities");
        private static readonly int[] ViewInstancesIds =
        {
            Shader.PropertyToID("_VgViewInstances0"), Shader.PropertyToID("_VgViewInstances1"),
            Shader.PropertyToID("_VgViewInstances2"), Shader.PropertyToID("_VgViewInstances3")
        };
        private static readonly int[] ViewStatisticsIds =
        {
            Shader.PropertyToID("_VgViewStatistics0"), Shader.PropertyToID("_VgViewStatistics1"),
            Shader.PropertyToID("_VgViewStatistics2"), Shader.PropertyToID("_VgViewStatistics3")
        };

        // The joint traversal kernels (-1 while a shader import and the script reload disagree).
        private readonly int _prepareNodesViewsKernel;
        private readonly int _nodesViewsKernel;
        private readonly int _prepareCandidatesViewsKernel;

        /// <summary>
        /// True when the view can take part in a joint traversal of a scene: the shader has the joint kernels, and every
        /// mesh has a hierarchy (the joint traversal lists no spans of meshes without one).
        /// </summary>
        public bool SupportsJointTraversal(VgScene scene)
        {
            return _prepareCandidatesViewsKernel >= 0 && _candidatesKernel >= 0 && scene.HierarchyLevels > 0 &&
                scene.ScanMeshCount == 0;
        }

        /// <summary>
        /// Records the main pass of a view of a joint traversal up to the hierarchy traversal. False when the pass has no
        /// instances or ranges to select from: then the view takes no part in the traversal, and RecordJointMainEnd with
        /// index -1 finishes its lists.
        /// </summary>
        public bool RecordJointMainStart(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            return RecordMainStart(cmd, scene, view, VgStandaloneSteps.MainSelection);
        }

        /// <summary>
        /// Records the rest of the main pass of a view after the joint traversal: the selection of its candidate clusters
        /// (index: its view in the traversal, -1 for none) and the finish of its lists.
        /// </summary>
        public void RecordJointMainEnd(CommandBuffer cmd, VgScene scene, in VgViewParameters view, JointHierarchy joint,
            int index)
        {
            // The views of the traversal set their parameters in between.
            SetViewParameters(cmd, scene, view);
            if (index >= 0)
            {
                BindKernel(cmd, _candidatesKernel, scene);
                cmd.SetComputeIntParam(_shader, CandidateCapacityId, joint.ViewCapacities[index]);
                cmd.SetComputeBufferParam(_shader, _candidatesKernel, CandidatesReadId, joint.Candidates);
                SetCandidateRegion(cmd, index * 4, JointCandidateExtraBytes + joint.ViewStarts[index] * 8, true);
                cmd.DispatchCompute(_shader, _candidatesKernel, joint.Dispatch, (uint)(index * 12));
                // Later traversals of one view read their own list from its start.
                SetCandidateRegion(cmd, 0, 0, false);
                RecordParts(cmd, scene);
            }
            RecordMainEnd(cmd, scene, VgStandaloneSteps.MainSelection);
        }

        /// <summary>The steps of <see cref="RecordJointStartStep"/> and <see cref="RecordJointEndStep"/>.</summary>
        public const int JointStartSteps = CullSteps + 2;
        public const int JointEndSteps = 7;

        /// <summary>
        /// RecordJointMainStart in steps: step n of one view does not need step n of another view, so all views can record a step
        /// before the next one, and the GPU can run them at the same time (LoogaGpuOverlap).
        /// False as RecordJointMainStart.
        /// </summary>
        public bool RecordJointStartStep(CommandBuffer cmd, VgScene scene, in VgViewParameters view, int step)
        {
            if (step == 0)
            {
                PrepareMain(cmd, scene, view);
                Dispatch(cmd, _clearKernel, scene, 1);
                return HasInstances(scene);
            }
            if (!HasInstances(scene)) return false;

            // The views share the parameters of one shader, so each step sets those of its view again. The kernels with one group
            // read only the list parameters.
            if (step == 3 || step == JointStartSteps - 1) SetListParameters(cmd, scene, view);
            else SetViewParameters(cmd, scene, view);
            if (step < JointStartSteps - 1) RecordCullStep(cmd, scene, view, step - 1);
            else Dispatch(cmd, _prepareKernel, scene, 1);
            return true;
        }

        /// <summary>
        /// Records the selection of the candidate clusters of a view after the joint traversal (index: its view in the traversal).
        /// </summary>
        public void RecordJointCandidates(CommandBuffer cmd, VgScene scene, in VgViewParameters view, JointHierarchy joint,
            int index)
        {
            SetViewParameters(cmd, scene, view);
            BindKernel(cmd, _candidatesKernel, scene);
            cmd.SetComputeIntParam(_shader, CandidateCapacityId, joint.ViewCapacities[index]);
            cmd.SetComputeBufferParam(_shader, _candidatesKernel, CandidatesReadId, joint.Candidates);
            SetCandidateRegion(cmd, index * 4, JointCandidateExtraBytes + joint.ViewStarts[index] * 8, true);
            cmd.DispatchCompute(_shader, _candidatesKernel, joint.Dispatch, (uint)(index * 12));
            // Later traversals of one view read their own list from its start.
            SetCandidateRegion(cmd, 0, 0, false);
        }

        /// <summary>Prepares <see cref="RecordJointEndStep"/>. bricks: the view draws bricks, setups: RecordBrickIndexedArguments.</summary>
        public void PrepareJointEnd(CommandBuffer cmd, VgScene scene, bool bricks, bool setups)
        {
            FindMaskedBinPass(scene);
            if (bricks) PrepareBrickBins(cmd, scene);
            _jointBricks = bricks && PrepareBrickArguments(cmd, scene, setups);
        }

        private bool _jointBricks;

        /// <summary>
        /// The rest of RecordJointMainEnd after the candidates, and the indexed brick arguments, in steps (as
        /// <see cref="RecordJointStartStep"/>). selected: the view took part in the traversal.
        /// </summary>
        public void RecordJointEndStep(CommandBuffer cmd, VgScene scene, in VgViewParameters view, Vector3 light, int step,
            bool selected)
        {
            if (step == 1) SetViewParameters(cmd, scene, view);
            else SetListParameters(cmd, scene, view);
            if (step < 2)
            {
                if (selected) RecordPartStep(cmd, scene, step);
                return;
            }
            if (step == 2)
            {
                Dispatch(cmd, _finishKernel, scene, 1);
                return;
            }
            // The masked bins and the brick arguments read the finished lists, and each writes its own buffers.
            RecordMaskedBinStep(cmd, scene, step - 3);
            if (_jointBricks && step < 5) RecordBrickArgumentStep(cmd, scene, light, step - 3);
        }

        // The parameters of the kernels that read only the lists of the view (SetViewParameters sets all).
        private void SetListParameters(CommandBuffer cmd, VgScene scene, in VgViewParameters view)
        {
            cmd.SetKeyword(_shader, _waveAppend, _waveAppendEnabled);
            cmd.SetComputeIntParam(_shader, RangeCountId, UsesRanges(scene) ? scene.RangeHighWater : 0);
            SetListLayout(cmd, _shader);
            SetPhase(cmd, 0, view.Occlusion && _hzbValid);
        }

        /// <summary>
        /// Grows the lists of the joint traversals of a frame before the first one records: the node list holds the nodes of all
        /// views of a group, the candidate list has a region for each view with its own capacity. slotIndices: the views, grouped in their order.
        /// </summary>
        public static void ReserveJointLists(JointHierarchy joint, VgView[] slots, int[] slotIndices, int count)
        {
            int nodes = 0;
            int candidates = 0;
            for (int first = 0; first < count; first += MaximumJointViews)
            {
                int groupNodes = 0;
                int groupCandidates = 0;
                for (int index = first; index < Math.Min(first + MaximumJointViews, count); index++)
                {
                    VgView view = slots[slotIndices[index]];
                    groupNodes = Math.Min(groupNodes + view._nodeCapacity, MaximumHierarchyEntries);
                    groupCandidates += view._candidateCapacity;
                }
                nodes = Math.Max(nodes, groupNodes);
                candidates = Math.Max(candidates, groupCandidates);
            }
            if (count > 1) joint.Ensure(nodes, candidates);
        }

        /// <summary>
        /// Records the joint hierarchy traversal of the views (after RecordJointMainStart of each, at most
        /// <see cref="MaximumJointViews"/>), with their parameters. The views share one compute shader. ReserveJointLists comes
        /// first.
        /// </summary>
        public static void RecordJointHierarchy(CommandBuffer cmd, VgScene scene, JointHierarchy joint, VgView[] views,
            VgViewParameters[] parameters, int count)
        {
            count = Math.Min(count, MaximumJointViews);
            if (count <= 0) return;

            VgView first = views[0];
            ComputeShader shader = first._shader;
            GraphicsBuffer pageMasks = null;
            GraphicsBuffer pageRects = null;
            for (int index = 0; index < count; index++)
            {
                VgView view = views[index];
                view.WriteViewState(parameters[index], joint.States, index * ViewStateVectors * 4);
                if (pageMasks == null && view._pageMasks != null)
                {
                    pageMasks = view._pageMasks;
                    pageRects = view._pageRects;
                }
            }
            cmd.SetBufferData(joint.StateBuffer, joint.States, 0, 0, count * ViewStateVectors * 4);
            cmd.SetComputeIntParam(shader, ViewCountId, count);
            cmd.SetComputeIntParam(shader, NodeCapacityId, joint.NodeCapacity);
            joint.PlaceViews(views, count);
            cmd.SetComputeIntParams(shader, ViewCandidateStartsId, joint.ViewStarts);
            cmd.SetComputeIntParams(shader, ViewCandidateCapacitiesId, joint.ViewCapacities);

            int kernel = first._prepareNodesViewsKernel;
            first.BindJointKernel(cmd, kernel, scene, joint, pageMasks, pageRects);
            for (int index = 0; index < MaximumJointViews; index++)
            {
                VgView view = views[Math.Min(index, count - 1)];
                cmd.SetComputeBufferParam(shader, kernel, ViewStatisticsIds[index], view.Statistics);
            }
            cmd.SetComputeBufferParam(shader, kernel, LevelArgsEvenId, joint.LevelArguments[0]);
            cmd.SetComputeBufferParam(shader, kernel, LevelArgsOddId, joint.LevelArguments[1]);
            cmd.DispatchCompute(shader, kernel, 1, 1, 1);

            kernel = first._nodesViewsKernel;
            first.BindJointKernel(cmd, kernel, scene, joint, pageMasks, pageRects);
            for (int index = 0; index < MaximumJointViews; index++)
            {
                VgView view = views[Math.Min(index, count - 1)];
                cmd.SetComputeBufferParam(shader, kernel, ViewInstancesIds[index], view._frame.VisibleInstances);
            }
            cmd.SetComputeBufferParam(shader, kernel, ViewStatesId, joint.StateBuffer);
            int levels = scene.HierarchyLevels;
            for (int level = 0; level < levels; level++)
            {
                GraphicsBuffer current = joint.LevelArguments[level & 1];
                cmd.SetComputeIntParam(shader, HierarchyLevelId, level);
                cmd.SetComputeBufferParam(shader, kernel, LevelArgsReadId, current);
                cmd.SetComputeBufferParam(shader, kernel, LevelArgsNextId, joint.LevelArguments[(level + 1) & 1]);
                cmd.DispatchCompute(shader, kernel, current, (uint)(level * LevelSlotWords * 4));
            }

            kernel = first._prepareCandidatesViewsKernel;
            first.BindJointKernel(cmd, kernel, scene, joint, pageMasks, pageRects);
            cmd.SetComputeBufferParam(shader, kernel, ViewDispatchId, joint.Dispatch);
            cmd.DispatchCompute(shader, kernel, 1, 1, 1);
        }

        // The scene buffers of a joint kernel (BindKernel) with the joint lists and the shared page masks.
        private void BindJointKernel(CommandBuffer cmd, int kernel, VgScene scene, JointHierarchy joint,
            GraphicsBuffer pageMasks, GraphicsBuffer pageRects)
        {
            BindKernel(cmd, kernel, scene);
            cmd.SetComputeBufferParam(_shader, kernel, NodesId, joint.Nodes);
            cmd.SetComputeBufferParam(_shader, kernel, CandidatesId, joint.Candidates);
            cmd.SetComputeBufferParam(_shader, kernel, PageMasksId, pageMasks ?? _noPageMasks);
            cmd.SetComputeBufferParam(_shader, kernel, PageRectsId, pageRects ?? _noPageMasks);
        }

        // The candidates that VgSelectCandidates reads: the byte of their count in the list header, the bytes from the first
        // list entry to the first entry of the region, and whether the kernel writes the hierarchy statistics (joint).
        private void SetCandidateRegion(CommandBuffer cmd, int countByte, int entryOffset, bool joint)
        {
            cmd.SetComputeIntParam(_shader, CandidateCountByteId, countByte);
            cmd.SetComputeIntParam(_shader, CandidateEntryOffsetId, entryOffset);
            cmd.SetComputeIntParam(_shader, CandidateJointId, joint ? 1 : 0);
        }

        // The view tests of a view for the joint traversal (LoogaVgCull.compute VgLoadViewState), with the same values as
        // SetViewParameters.
        private void WriteViewState(in VgViewParameters view, uint[] target, int offset)
        {
            int planeCount = SetPlanes(view);
            for (int plane = 0; plane < MaximumPlanes; plane++)
            {
                WriteVector(target, offset + plane * 4, plane < planeCount ? _planeData[plane] : Vector4.zero);
            }
            WriteVector(target, offset + 40, new Vector4(view.LodPosition.x, view.LodPosition.y, view.LodPosition.z,
                view.PixelsPerUnit));
            WriteVector(target, offset + 44, view.PageMaskRowX);
            WriteVector(target, offset + 48, view.PageMaskRowY);
            target[offset + 52] = (uint)PageMaskMode(view);
            target[offset + 53] = (uint)view.PageMaskWord;
            target[offset + 54] = (uint)view.PageMaskFirst.x;
            target[offset + 55] = (uint)view.PageMaskFirst.y;
            target[offset + 56] = (uint)planeCount;
            target[offset + 57] = view.Orthographic ? 1u : 0u;
            target[offset + 58] = view.ShadowView ? (uint)view.WindCasters : 0u;
            target[offset + 59] = 0u;
            WriteVector(target, offset + 60, new Vector4(view.ErrorPixels, view.TriangleErrorPixels, view.WindBrickErrorPixels,
                0f));
            target[offset + 64] = (uint)PageMaskWindowPages(view);
            target[offset + 65] = (uint)Mathf.Max(view.PageMaskLevel, 0);
            target[offset + 66] = 0u;
            target[offset + 67] = 0u;
        }

        private static void WriteVector(uint[] target, int offset, Vector4 value)
        {
            target[offset] = (uint)BitConverter.SingleToInt32Bits(value.x);
            target[offset + 1] = (uint)BitConverter.SingleToInt32Bits(value.y);
            target[offset + 2] = (uint)BitConverter.SingleToInt32Bits(value.z);
            target[offset + 3] = (uint)BitConverter.SingleToInt32Bits(value.w);
        }

        // The page test mode of a view (_VgPageMaskParameters.x): 0 none, 1 the filled texels of the pages to fill, 2 whole
        // pages, 3 whole pages that the selected casters mark.
        private static int PageMaskMode(in VgViewParameters view)
        {
            if (view.PageMasks == null || view.PageRects == null) return 0;

            return view.PageMarks != null ? 3 : view.PageMaskWholePages ? 2 : 1;
        }

        private static int PageMaskWindowPages(in VgViewParameters view)
        {
            return Mathf.Clamp(view.PageMaskWindow, 1, LoogaSoft.Shadows.LoogaShadowPageStatistics.TableSize);
        }

        /// <summary>
        /// The lists of a joint traversal: the node list of all views, the candidate list with one region for each view, the
        /// level arguments, the view states and the candidate dispatch of each view. The lists grow at once, and shrink after
        /// <see cref="HierarchyShrinkReadbacks"/> traversals that needed at most half of them.
        /// </summary>
        public sealed class JointHierarchy : IDisposable
        {
            public GraphicsBuffer Nodes { get; private set; }
            public GraphicsBuffer Candidates { get; private set; }
            public GraphicsBuffer[] LevelArguments { get; private set; }
            public GraphicsBuffer StateBuffer { get; private set; }
            public GraphicsBuffer Dispatch { get; private set; }
            public int NodeCapacity { get; private set; }
            /// <summary>The entries of the candidate list for all views of a traversal.</summary>
            public int CandidateCapacity { get; private set; }
            /// <summary>The first candidate entry of each view of the last traversal (<see cref="PlaceViews"/>).</summary>
            public int[] ViewStarts { get; } = new int[MaximumJointViews];
            /// <summary>The candidate entries of each view of the last traversal.</summary>
            public int[] ViewCapacities { get; } = new int[MaximumJointViews];
            private int _peakNodes;
            private int _peakCandidates;
            private int _traversals;
            /// <summary>The view states of the next traversal (RecordJointHierarchy).</summary>
            public uint[] States { get; } = new uint[MaximumJointViews * ViewStateVectors * 4];

            /// <summary>
            /// Gives each view a candidate region with the capacity of its own list. The needs of the views are very
            /// different, so equal regions waste most of the list.
            /// </summary>
            public void PlaceViews(VgView[] views, int count)
            {
                int start = 0;
                for (int index = 0; index < MaximumJointViews; index++)
                {
                    int capacity = index < count ? Math.Min(views[index]._candidateCapacity, CandidateCapacity - start) : 0;
                    ViewStarts[index] = start;
                    ViewCapacities[index] = capacity;
                    start += capacity;
                }
            }

            public void Ensure(int nodeCapacity, int candidateCapacity)
            {
                // Steps, so that other groups of views do not allocate the list again for some entries.
                candidateCapacity = (candidateCapacity + CandidateStep - 1) / CandidateStep * CandidateStep;
                if (LevelArguments == null)
                {
                    LevelArguments = new GraphicsBuffer[2];
                    for (int index = 0; index < 2; index++)
                    {
                        LevelArguments[index] = new GraphicsBuffer(
                            GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw, LevelSlots * LevelSlotWords,
                            4) { name = "Looga VG Joint Level Arguments" };
                        // Zero dispatches until the first traversal writes them: a new buffer has undefined contents.
                        LevelArguments[index].SetData(new uint[LevelSlots * LevelSlotWords]);
                    }
                    StateBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaximumJointViews * ViewStateVectors,
                        16) { name = "Looga VG Joint View States" };
                    Dispatch = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
                        MaximumJointViews * 3, 4) { name = "Looga VG Joint Candidate Dispatch" };
                    Dispatch.SetData(new uint[MaximumJointViews * 3]);
                }
                // The views of a frame change, so one traversal with small lists does not shrink the shared lists.
                _peakNodes = Math.Max(_peakNodes, nodeCapacity);
                _peakCandidates = Math.Max(_peakCandidates, candidateCapacity);
                if (++_traversals >= HierarchyShrinkReadbacks)
                {
                    if (_peakNodes <= NodeCapacity / 2) NodeCapacity = 0;
                    if (_peakCandidates <= CandidateCapacity / 2) CandidateCapacity = 0;
                    nodeCapacity = _peakNodes;
                    candidateCapacity = _peakCandidates;
                    _traversals = _peakNodes = _peakCandidates = 0;
                }
                nodeCapacity = Math.Clamp(Math.Max(nodeCapacity, NodeCapacity), 1, MaximumHierarchyEntries);
                if (Nodes == null || nodeCapacity != NodeCapacity)
                {
                    Nodes?.Release();
                    NodeCapacity = nodeCapacity;
                    Nodes = new GraphicsBuffer(GraphicsBuffer.Target.Raw, HierarchyHeaderWords + nodeCapacity * 2, 4)
                    {
                        name = "Looga VG Joint Hierarchy Nodes"
                    };
                }
                candidateCapacity = Math.Clamp(Math.Max(candidateCapacity, CandidateCapacity), 1,
                    MaximumJointViews * MaximumHierarchyEntries);
                if (Candidates == null || candidateCapacity != CandidateCapacity)
                {
                    Candidates?.Release();
                    CandidateCapacity = candidateCapacity;
                    Candidates = new GraphicsBuffer(GraphicsBuffer.Target.Raw,
                        HierarchyHeaderWords + JointCandidateExtraBytes / 4 + candidateCapacity * 2, 4)
                    {
                        name = "Looga VG Joint Hierarchy Candidates"
                    };
                }
            }

            public void Dispose()
            {
                Nodes?.Release();
                Nodes = null;
                Candidates?.Release();
                Candidates = null;
                StateBuffer?.Release();
                StateBuffer = null;
                Dispatch?.Release();
                Dispatch = null;
                if (LevelArguments != null)
                {
                    foreach (GraphicsBuffer buffer in LevelArguments)
                    {
                        buffer?.Release();
                    }
                    LevelArguments = null;
                }
                NodeCapacity = 0;
                CandidateCapacity = 0;
            }
        }
    }
}
