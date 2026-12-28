using System;
using System.Collections.Generic;
using System.Linq;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry
{
    // One shading job for many materials (VgCameraRenderer.ManyMaterialJobs). The materials of a group have the same compute shader, the same
    // keywords and the same sampler settings. As in the bindless shading of Unreal Nanite, all 64 pixels of a shading group have one material:
    // the group reads its values from a row of a constant buffer, and its textures from the permanent texture list (LoogaBindlessTextures,
    // LoogaVgManyMaterials.hlsl). The triangle and the voxel pixels have their own, smaller shaders, also as in Unreal (LoogaVgResolve.hlsl).
    // A material with run-time values (VgMaterialValues), a texture that the list cannot take, or too few partners keeps its own job.
    internal sealed partial class VgComputeShading
    {
        // The rows that a job can read (LoogaVgManyMaterials.hlsl LOOGA_VG_ROWS): a constant buffer has at most 64 KB.
        private const int RowsPerBlock = 64;
        private const int BlockBytes = 65536;
        // The texture numbers of a row.
        private const int MapsPerMaterial = 16;
        // A group has three jobs: the full shader, the triangles and the voxels. They take the dispatch records of its first three bins.
        private const int SmallestGroup = 3;
        private const string RowKernelName = "VgStoreMaterial";
        internal const string TrianglesKeyword = "LOOGA_VG_TRIANGLES";
        internal const string VoxelsKeyword = "LOOGA_VG_VOXELS";

        private static readonly int MaterialRowsId = Shader.PropertyToID("LoogaVgMaterialRows");
        private static readonly int MaterialRowsWriteId = Shader.PropertyToID("_LoogaVgMaterialsWrite");
        private static readonly int MaterialRowId = Shader.PropertyToID("_LoogaVgMaterialRow");
        private static readonly int MaterialMapsId = Shader.PropertyToID("_LoogaVgMaterialMaps");
        // The shaders for many materials have no variant with it.
        private static readonly GlobalKeyword OctNormals = GlobalKeyword.Create("_GBUFFER_NORMALS_OCT");

        // The compute forms that have a shader for many materials: the texture order is the one of the ManyMaterials.hlsl file. samplers: the
        // textures whose sampler the shader uses.
        private readonly ManyForm[] _manyForms =
        {
            new("LoogaFoliageVgShade", "LoogaFoliageVgShadeMany", "LoogaFoliageVgMaterialRow", new[] { 0, 1 },
                "_BaseMap", "_BumpMap", "_ThicknessMap", "_MaskMap", "_GlowMap"),
            new("LoogaBarkVgShade", "LoogaBarkVgShadeMany", "LoogaBarkVgMaterialRow", new[] { 0, 1, 5 },
                "_BaseMap", "_BumpMap", "_MetallicGlossMap", "_SpecGlossMap", "_OcclusionMap", "_MaskMap", "_ThicknessMap", "_Layer2Map",
                "_Layer2BumpMap", "_Layer2MaskMap", "_SurfaceMaskMap", "_TopLayerMap", "_TopLayerNormalMap")
        };
        private readonly BinMaterial[] _binMaterials = Enumerable.Range(0, VgScene.MaximumMaterialBins).Select(_ => new BinMaterial()).ToArray();
        private readonly bool[] _grouped = new bool[VgScene.MaximumMaterialBins];
        // The voxel list of each bin and the jobs of each list (VgView.SetGroupLists).
        private readonly int[] _groupLists = new int[VgScene.MaximumMaterialBins];
        private readonly int[] _listJobs = new int[VgScene.MaximumMaterialBins];
        private readonly List<GroupJob> _groupJobs = new();
        private readonly Dictionary<string, ShadeShader> _groupShaders = new();
        private readonly int[] _mapNumbers = new int[MapsPerMaterial];
        // The block and the row of each bin.
        private readonly Vector2Int[] _rows = new Vector2Int[VgScene.MaximumMaterialBins];
        private int _blockCount;
        // The row shaders write _materialRows. A constant buffer cannot have random writes, so the jobs read a copy.
        private GraphicsBuffer _materialRows;
        private GraphicsBuffer _materialConstants;
        private bool _groupsOn;

        private sealed class ManyForm
        {
            public readonly string Compute;
            public readonly int[] Maps;
            public readonly int[] Samplers;
            private readonly string _manyPath;
            private readonly string _rowPath;
            private bool _loaded;

            public ManyForm(string compute, string manyPath, string rowPath, int[] samplers, params string[] maps)
            {
                Compute = compute;
                _manyPath = manyPath;
                _rowPath = rowPath;
                Samplers = samplers;
                Maps = maps.Select(Shader.PropertyToID).ToArray();
            }

            public ComputeShader Many { get; private set; }

            /// <summary>The shader that writes the row of a material, or null when the form does not work on this device.</summary>
            public ShadeShader Row { get; private set; }

            public void Load()
            {
                if (_loaded) return;

                _loaded = true;
                Many = Resources.Load<ComputeShader>(_manyPath);
                var row = Resources.Load<ComputeShader>(_rowPath);
                if (Many == null || row == null || !Many.HasKernel(KernelName) || !row.HasKernel(RowKernelName)) return;
                if (!Many.IsSupported(Many.FindKernel(KernelName)) || !row.IsSupported(row.FindKernel(RowKernelName))) return;

                Row = new ShadeShader { Compute = row, Kernel = row.FindKernel(RowKernelName), Keywords = Array.Empty<LocalKeyword>() };
            }
        }

        // The state of a material bin at its last change.
        private sealed class BinMaterial
        {
            public Material Material;
            public int Crc;
            public ManyForm Form;
            // Materials with the same key can share a job. Null: the material keeps its own job.
            public string Key;
            public readonly Texture2D[] Textures = new Texture2D[MapsPerMaterial];
            public readonly int[] Numbers = new int[MapsPerMaterial];
            // True: the row does not have the values yet.
            public bool Changed;
        }

        private struct GroupJob
        {
            public ShadeShader Shade;
            // The material whose samplers the job takes.
            public Material Material;
            // The number of its record in VgView.BinDispatch.
            public int Job;
            public int Kind;
            public int Materials;
            public int Block;
        }

        /// <summary>
        /// Finds the groups of this frame. Call it before the pixel lists. Returns the lists for <see cref="VgView.SetGroupLists"/>, or null
        /// when each material has its own job.
        /// </summary>
        /// <param name="packed">True when the shading takes pixel lists.</param>
        /// <param name="jobs">The jobs of each list.</param>
        public int[] PrepareGroups(VgScene scene, bool packed, out int[] jobs)
        {
            jobs = _listJobs;
            // The shaders for many materials have no code for assembly parts.
            if (!VgCameraRenderer.ManyMaterialJobs || !packed || scene.AssemblyMeshCount > 0 || Shader.IsKeywordEnabled(OctNormals) ||
                !LoogaBindlessTextures.Supported)
            {
                ReleaseGroups();
                return null;
            }

            bool changed = !_groupsOn;
            _groupsOn = true;
            for (int bin = 0; bin < _binMaterials.Length; bin++)
            {
                BinMaterial state = _binMaterials[bin];
                Material material = bin < scene.MaterialBinSlots ? scene.GetMaterialBin(bin) : null;
                int crc = material != null ? material.ComputeCRC() : 0;
                if (ReferenceEquals(material, state.Material) && crc == state.Crc) continue;

                string key = state.Key;
                // A list of voxel pixels can have the number of a bin that had no material.
                changed |= state.Material == null != (material == null);
                Update(state, material, crc);
                changed |= key != state.Key;
            }
            if (changed) BuildGroups();
#if UNITY_EDITOR
            RestoreGroupKeywords();
#endif
            return _groupJobs.Count > 0 ? _groupLists : null;
        }

        private void Update(BinMaterial state, Material material, int crc)
        {
            ReleaseTextures(state);
            state.Material = material;
            state.Crc = crc;
            state.Key = null;
            state.Form = null;
            state.Changed = true;
            if (material == null || !Shades(material, out _)) return;

            ShadeShader shade = GetShader(material);
            ManyForm form = Array.Find(_manyForms, candidate => candidate.Compute == shade.Compute.name);
            if (form == null || UsesValues(shade, material)) return;

            form.Load();
            if (form.Row == null) return;

            MaterialLayout layout = GetLayout(material.shader);
            for (int map = 0; map < form.Maps.Length; map++)
            {
                int index = Array.IndexOf(layout.Ids, form.Maps[map]);
                // The variant does not read a texture that its shader does not have.
                if (index < 0) continue;

                Texture texture = material.GetTexture(form.Maps[map]);
                if (texture == null) texture = layout.Defaults[index];
                state.Textures[map] = texture as Texture2D;
                state.Numbers[map] = LoogaBindlessTextures.Acquire(state.Textures[map]);
                if (state.Numbers[map] != 0) continue;

                state.Textures[map] = null;
                ReleaseTextures(state);
                return;
            }
            IEnumerable<string> keywords = shade.Keywords.Where(keyword => material.IsKeywordEnabled(keyword.name)).Select(keyword => keyword.name)
                .OrderBy(name => name, StringComparer.Ordinal);
            state.Form = form;
            state.Key = $"{form.Compute} {string.Join(" ", keywords)}|{string.Join("|", form.Samplers.Select(map => Sampler(state.Textures[map])))}";
        }

        // The sampler settings of a texture. With forced anisotropic filtering, the level of the texture does not count.
        private static string Sampler(Texture2D texture)
        {
            string level = QualitySettings.anisotropicFiltering == AnisotropicFiltering.ForceEnable ? "" : texture.anisoLevel.ToString();
            return $"{texture.filterMode} {texture.wrapModeU} {texture.wrapModeV} {texture.mipMapBias} {level}";
        }

        private static void ReleaseTextures(BinMaterial state)
        {
            for (int map = 0; map < MapsPerMaterial; map++)
            {
                if (state.Numbers[map] != 0) LoogaBindlessTextures.Release(state.Numbers[map]);
                state.Numbers[map] = 0;
                state.Textures[map] = null;
            }
        }

        private void BuildGroups()
        {
            _groupJobs.Clear();
            Array.Clear(_grouped, 0, _grouped.Length);
            var groups = new Dictionary<string, List<int>>();
            var freeLists = new Queue<int>();
            for (int bin = 0; bin < _binMaterials.Length; bin++)
            {
                _groupLists[bin] = bin;
                _listJobs[bin] = PackJobs(bin, bin, false);
                if (_binMaterials[bin].Material == null) freeLists.Enqueue(bin);
                string key = _binMaterials[bin].Key;
                if (key == null) continue;

                if (!groups.TryGetValue(key, out List<int> bins)) groups[key] = bins = new List<int>();
                bins.Add(bin);
            }
            _blockCount = 0;
            foreach ((string key, List<int> bins) in groups.SelectMany(group => Blocks(group.Value).Select(part => (group.Key, part))))
            {
                // Each material needs a second list, for its voxel pixels. The materials without one keep their own jobs.
                if (bins.Count > freeLists.Count) bins.RemoveRange(freeLists.Count, bins.Count - freeLists.Count);
                if (bins.Count < SmallestGroup) continue;

                Material material = _binMaterials[bins[0]].Material;
                ShadeShader[] shades = Enumerable.Range(0, SmallestGroup)
                    .Select(kind => GetGroupShader(key, _binMaterials[bins[0]].Form, material, kind)).ToArray();
                // A variant that does not compile: its materials keep their own jobs.
                if (shades.Any(shade => !shade.Compute.IsSupported(shade.Kernel))) continue;

                int block = _blockCount++;
                for (int row = 0; row < bins.Count; row++)
                {
                    int bin = bins[row];
                    _rows[bin] = new Vector2Int(block, row);
                    int voxels = freeLists.Dequeue();
                    _groupLists[bin] = voxels | row << 8;
                    _listJobs[bin] = PackJobs(bins[0], bins[1], false);
                    _listJobs[voxels] = PackJobs(bins[0], bins[2], true);
                    _grouped[bin] = true;
                    _binMaterials[bin].Changed = true;
                }
                for (int kind = 0; kind < SmallestGroup; kind++)
                {
                    _groupJobs.Add(new GroupJob
                    {
                        Shade = shades[kind], Material = material, Job = bins[kind], Kind = kind, Materials = bins.Count, Block = block
                    });
                }
            }
            // The jobs of one kind together.
            _groupJobs.Sort((first, second) => second.Kind.CompareTo(first.Kind));
            VgCameraRenderer.ManyMaterialReport = $"{_grouped.Count(grouped => grouped)} materials in groups: " + string.Join(", ",
                _groupJobs.Where(job => job.Kind == 0).Select(job => $"{job.Shade.Compute.name} x {job.Materials}"));
        }

        private static IEnumerable<List<int>> Blocks(List<int> bins)
        {
            for (int first = 0; first < bins.Count; first += RowsPerBlock)
            {
                yield return bins.GetRange(first, Math.Min(RowsPerBlock, bins.Count - first));
            }
        }

        private static int PackJobs(int full, int small, bool voxels)
        {
            return full | small << 8 | (voxels ? 1 << 16 : 0);
        }

        // A copy of the compute shader for each group and kind (0 = full, 1 = triangles, 2 = voxels), with its keywords always set: a change of
        // the keywords of one shader in each frame costs CPU time.
        private ShadeShader GetGroupShader(string key, ManyForm form, Material material, int kind)
        {
            string name = $"{form.Many.name} {kind} {key}";
            if (_groupShaders.TryGetValue(name, out ShadeShader shade) && shade.Compute != null) return shade;

            ShadeShader source = GetShader(material);
            ComputeShader compute = Object.Instantiate(form.Many);
            compute.name = form.Many.name;
            compute.hideFlags = HideFlags.HideAndDontSave;
            foreach (LocalKeyword keyword in compute.keywordSpace.keywords)
            {
                if (keyword.isOverridable) continue;

                bool on = keyword.name switch
                {
                    TrianglesKeyword => kind == 1,
                    VoxelsKeyword => kind == 2,
                    _ => material.IsKeywordEnabled(keyword.name)
                };
                compute.SetKeyword(keyword, on);
            }
            shade = new ShadeShader
            {
                Compute = compute,
                Kernel = compute.FindKernel(KernelName),
                Keywords = Array.Empty<LocalKeyword>(),
                Optional2D = source.Optional2D,
                Optional3D = source.Optional3D,
                OptionalArrays = source.OptionalArrays
            };
#if UNITY_EDITOR
            shade.GroupKeywords = compute.enabledKeywords.Select(keyword => keyword.name).ToArray();
#endif
            _groupShaders[name] = shade;
            return shade;
        }

#if UNITY_EDITOR
        // An import of any shader turns off all keywords of the copies. The plants then have no moss, mask map or backlighting.
        private void RestoreGroupKeywords()
        {
            foreach (ShadeShader shade in _groupShaders.Values)
            {
                foreach (string keyword in shade.GroupKeywords)
                {
                    if (!shade.Compute.IsKeywordEnabled(keyword)) shade.Compute.EnableKeyword(keyword);
                }
            }
        }
#endif

        // Before the jobs: the texture list of this frame, and the rows of the materials that changed.
        private void RecordGroupInputs(CommandBuffer cmd)
        {
            if (_groupJobs.Count == 0) return;

            int words = _blockCount * BlockBytes / 4;
            if (_materialRows == null || _materialRows.count < words)
            {
                ReleaseRows();
                _materialRows = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.CopySource, words, 4)
                {
                    name = "Looga VG Material Rows"
                };
                _materialConstants = new GraphicsBuffer(GraphicsBuffer.Target.Constant | GraphicsBuffer.Target.CopyDestination, words, 4)
                {
                    name = "Looga VG Material Constants"
                };
                foreach (BinMaterial state in _binMaterials) state.Changed = true;
            }
            bool stored = false;
            for (int bin = 0; bin < _binMaterials.Length; bin++)
            {
                BinMaterial state = _binMaterials[bin];
                if (!_grouped[bin] || !state.Changed) continue;

                state.Changed = false;
                stored = true;
                ShadeShader row = state.Form.Row;
                BindMaterial(cmd, row, state.Material);
                Array.Copy(state.Numbers, _mapNumbers, MapsPerMaterial);
                cmd.SetComputeIntParams(row.Compute, MaterialRowId, _rows[bin].x, _rows[bin].y, 0, 0);
                cmd.SetComputeIntParams(row.Compute, MaterialMapsId, _mapNumbers);
                cmd.SetComputeBufferParam(row.Compute, row.Kernel, MaterialRowsWriteId, _materialRows);
                cmd.DispatchCompute(row.Compute, row.Kernel, 1, 1, 1);
            }
            if (stored) cmd.CopyBuffer(_materialRows, _materialConstants);
            LoogaBindlessTextures.Refresh(cmd);
        }

        private void RecordGroupJobs(CommandBuffer cmd, VgView view, Action<ShadeShader, Material, int> recordJob)
        {
            if (_groupJobs.Count == 0) return;

            LoogaBindlessTextures.Begin(cmd);
            foreach (GroupJob job in _groupJobs)
            {
                cmd.SetComputeConstantBufferParam(job.Shade.Compute, MaterialRowsId, _materialConstants, job.Block * BlockBytes, BlockBytes);
                cmd.SetComputeBufferParam(job.Shade.Compute, job.Shade.Kernel, VgView.GroupTableId, view.GroupTable);
                LoogaBindlessTextures.Bind(cmd, job.Shade.Compute, job.Shade.Kernel);
                recordJob(job.Shade, job.Material, job.Job);
            }
            LoogaBindlessTextures.End(cmd);
        }

        private void ReleaseGroups()
        {
            if (!_groupsOn) return;

            _groupsOn = false;
            VgCameraRenderer.ManyMaterialReport = "off";
            _groupJobs.Clear();
            Array.Clear(_grouped, 0, _grouped.Length);
            foreach (BinMaterial state in _binMaterials) Update(state, null, 0);
            foreach (ShadeShader shade in _groupShaders.Values) CoreUtils.Destroy(shade.Compute);
            _groupShaders.Clear();
            ReleaseRows();
        }

        private void ReleaseRows()
        {
            _materialRows?.Dispose();
            _materialRows = null;
            _materialConstants?.Dispose();
            _materialConstants = null;
        }
    }
}
