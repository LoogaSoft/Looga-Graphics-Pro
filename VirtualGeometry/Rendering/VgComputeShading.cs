using System.Collections.Generic;
using LoogaSoft.Instancing;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // Compute shading of the virtual geometry material bins. As Unreal 5.4 shades Nanite materials in compute for each
    // shading bin, a material whose shader names a compute shader in its subshader tag "VgShadeCompute" (a Resources
    // path, kernel VgShadeTiles) shades the pixels of its bin with one 8 x 8 group for each tile of the bin, or with one
    // group for 64 pixels of the pixel list of the bin (LoogaVgClassify.compute _VgBinDispatch). The material values go to the compute shader by name: a compute shader
    // reads global shader properties and the members of its named constant buffers (UnityPerMaterial).
    // The kernel writes the G-buffer values to the shade target (20 bytes for each pixel, LoogaFoliageVgShadeTarget.hlsl):
    // URP G-buffer targets have no random write access. The "VgShadeCopy" pass of the material then draws the tiles of the
    // bin as the VgResolve pass does (depth test, stencil) and copies the values into the G-buffer.
    internal sealed partial class VgComputeShading
    {
        internal const string ShadeComputeTag = "VgShadeCompute";
        // The globals that the compute form reads and that a feature sets only while it is on: "name:2D name:3D
        // name:2DArray ...".
        internal const string OptionalTexturesTag = "VgShadeOptionalTextures";
        // The material keywords of the VgResolve pass that the compute form does not have ("name name ..."). A material
        // with one of them on draws its VgResolve pass. This keeps the variant count of the compute form low.
        internal const string UnsupportedKeywordsTag = "VgShadeUnsupportedKeywords";
        // The group of the compute form. "Solid": the opaque surfaces (Looga Lit, the rock faces), which
        // VgCameraRenderer.SolidComputeShading turns on and off. No tag: the plants (always on with compute shading).
        internal const string ShadeGroupTag = "VgShadeComputeGroup";
        internal const string SolidGroup = "Solid";
        // The run-time material values outside the shader properties that the compute form reads ("name:2D name:Vector
        // name:Float ..."), and the material keyword that turns them on. VgMaterialValues holds them for each material.
        internal const string MaterialValuesTag = "VgShadeMaterialValues";
        internal const string MaterialValuesKeywordTag = "VgShadeMaterialValuesKeyword";
        // The material keywords that have no compute form together with the keyword of the run-time values, for example
        // because the variant binds more resources than a compute shader can.
        internal const string ValuesUnsupportedKeywordsTag = "VgShadeMaterialValuesUnsupportedKeywords";
        internal const string CopyPassName = VgMaterials.ShadeCopyPassName;
        internal const string KernelName = "VgShadeTiles";
        // The keyword of a compute form for a scene with assembly meshes (LoogaVgResolve.hlsl). No material has it.
        internal const string AssembliesKeyword = "LOOGA_VG_ASSEMBLIES";
        private static readonly ProfilingSampler ShadeSampler = new("Looga VG Compute Shade");

        private static readonly int ShadeTargetId = Shader.PropertyToID("_VgShadeTarget");
        private static readonly int ShadeTargetLightingId = Shader.PropertyToID("_VgShadeTargetLighting");
        private static readonly int ShadeSizeId = Shader.PropertyToID("_VgShadeSize");
        private static readonly int ShadeDirectId = Shader.PropertyToID("_VgShadeDirect");
        private static readonly int SceneDepthId = Shader.PropertyToID("_VgSceneDepth");
        private static readonly int[] GBufferIds =
        {
            Shader.PropertyToID("_VgGBuffer0"), Shader.PropertyToID("_VgGBuffer1"), Shader.PropertyToID("_VgGBuffer2"),
            Shader.PropertyToID("_VgGBuffer3")
        };
        private static readonly int CopyBinsId = Shader.PropertyToID("_VgShadeCopyBins");
        // The _VgResolveBin value of the copy draw of all bins (LoogaFoliageVgShadeCopyPass.hlsl).
        internal const int AllBins = VgScene.MaximumMaterialBins;
        // One bit for each bin, 16 bits in each float (a float holds them exactly).
        private const int CopyBinsPerFloat = 16;

        // The global keywords of G-buffer inputs and outputs that the compute kernels do not have: with one of them on,
        // the bins draw their VgResolve pass.
        internal static readonly GlobalKeyword[] UnsupportedKeywords =
        {
            GlobalKeyword.Create("SHADOWS_SHADOWMASK"), GlobalKeyword.Create("LIGHTMAP_SHADOW_MIXING"),
            GlobalKeyword.Create("_DEFERRED_MIXED_LIGHTING"), GlobalKeyword.Create("_WRITE_RENDERING_LAYERS"),
            GlobalKeyword.Create("_LIGHT_LAYERS"), GlobalKeyword.Create("_DBUFFER_MRT1"),
            GlobalKeyword.Create("_DBUFFER_MRT2"), GlobalKeyword.Create("_DBUFFER_MRT3"),
            GlobalKeyword.Create("_SCREEN_SPACE_IRRADIANCE"), GlobalKeyword.Create("PROBE_VOLUMES_L1"),
            GlobalKeyword.Create("PROBE_VOLUMES_L2"), GlobalKeyword.Create("EVALUATE_SH_MIXED"),
            GlobalKeyword.Create("EVALUATE_SH_VERTEX")
        };

        // The compute shader of a material shader (null: the shader has none, or it is not supported).
        private sealed class ShadeShader
        {
            public ComputeShader Compute;
            public int Kernel;
            // The local keywords of the compute shader: each takes the state of the material keyword of the same name.
            public LocalKeyword[] Keywords;
            // The keyword for a scene with assembly meshes (AssembliesKeyword). HasAssemblies is false when the compute
            // shader does not have it: then its code always covers them.
            public bool HasAssemblies;
            public LocalKeyword Assemblies;
            // The optional globals of the material shader (OptionalTexturesTag): 2D, 3D and 2D array.
            public int[] Optional2D;
            public int[] Optional3D;
            public int[] OptionalArrays;
            // The keywords of the material shader that send a material to its VgResolve pass (UnsupportedKeywordsTag).
            public LocalKeyword[] ResolveKeywords;
            // True for the "Solid" group (ShadeGroupTag).
            public bool Solid;
            // The material keyword of the run-time values (MaterialValuesKeywordTag) and the values. HasValues is false
            // when the shader has no valid keyword or no values (a default LocalKeyword logs an error when it is read).
            public bool HasValues;
            public LocalKeyword ValuesKeyword;
            public MaterialValue[] Values;
            // The keywords that send a material with run-time values to its VgResolve pass (ValuesUnsupportedKeywordsTag).
            public LocalKeyword[] ValuesResolveKeywords;
#if UNITY_EDITOR
            // The keyword list of the material shader. An import of the shader makes a new list, and the keywords of the old
            // list then log an error at each use.
            public LocalKeywordSpace KeywordSpace;
            // The keywords that stay on in a copy for a group of materials (RestoreGroupKeywords), or null.
            public string[] GroupKeywords;
#endif
        }

        internal enum MaterialValueType
        {
            Texture2D,
            Vector,
            Float
        }

        // One run-time material value of MaterialValuesTag.
        internal readonly struct MaterialValue
        {
            public readonly int Id;
            public readonly MaterialValueType Type;

            public MaterialValue(int id, MaterialValueType type)
            {
                Id = id;
                Type = type;
            }
        }

        // The properties of a material shader, as the compute shader reads them.
        private sealed class MaterialLayout
        {
            public int[] Ids;
            public ShaderPropertyType[] Types;
            public bool[] Gamma;
            // The _ST and _TexelSize vectors of a texture property (0 = none).
            public int[] ScaleOffsetIds;
            public int[] TexelSizeIds;
            // The texture of an unassigned texture property (its default name).
            public Texture[] Defaults;
            // The indices of the texture properties.
            public int[] Textures;
        }

        // The block of a material without run-time values.
        private MaterialPropertyBlock _noValues;
        private MaterialPropertyBlock NoValues => _noValues ??= new MaterialPropertyBlock();
        private readonly Dictionary<Shader, ShadeShader> _shaders = new();
        private readonly Dictionary<Shader, MaterialLayout> _layouts = new();
        private readonly int[] _size = new int[4];
        private readonly int[] _copyMask = new int[VgScene.MaximumMaterialBins / CopyBinsPerFloat];
        private readonly Vector4[] _copyBins = new Vector4[VgScene.MaximumMaterialBins / CopyBinsPerFloat / 4];
        private RenderTexture _target;
        private RenderTexture _targetLighting;
        // The random write targets of the direct writes while they are off (LoogaFoliageVgShadeTarget.hlsl _VgGBuffer0-3).
        private RenderTexture _noGBuffer;
        private RenderTexture _noShadowPoses;
        private static readonly int ShadowPoseStoreId = Shader.PropertyToID("_VgShadowPoseStore");
        private static readonly int ShadowPoseOffsetsId = Shader.PropertyToID("_VgShadowPoseOffsets");

        // A compute dispatch fails when a texture it reads was never set (a pixel shader takes a default). The material
        // shader lists the globals that its feature owners set only while the feature is on (OptionalTexturesTag); the
        // material samples them only then, so a dispatch binds a black texture for each one that is not set. The owners
        // set them with Shader.SetGlobalTexture, so Shader.GetGlobalTexture sees them.
        private Texture3D _black3D;
        // The 1 x 1 textures of unset 3D and 2D array material properties, by dimension and default name (GetLayout).
        private readonly Dictionary<(TextureDimension, string), Texture> _defaultTextures = new();

        /// <summary>
        /// True when the compute kernels cover the G-buffer inputs and outputs of this frame (no unsupported keyword).
        /// </summary>
        public static bool Supported => EnabledUnsupportedKeyword == null;

        /// <summary>The first global keyword that turns off the compute shading of this frame, or null.</summary>
        public static string EnabledUnsupportedKeyword
        {
            get
            {
                foreach (GlobalKeyword keyword in UnsupportedKeywords)
                {
                    if (Shader.IsKeywordEnabled(keyword)) return keyword.name;
                }
                return null;
            }
        }

        /// <summary>
        /// True in a player: VgShaderStripping leaves the VgResolve pixel pass out of a build for the materials that shade in
        /// compute, so the comparison switches (<see cref="VgCameraRenderer.SolidComputeShading"/>,
        /// <see cref="VgCameraRenderer.RuntimeValueComputeShading"/>, full screen binning) count only in the editor.
        /// </summary>
        public static bool PixelPassStripped => !Application.isEditor;

        /// <summary>
        /// A material of the last <see cref="Record"/> that shades in compute (null: none). Its copy pass with the bin
        /// <see cref="AllBins"/> writes the pixels of all these bins in one draw: the pass has the same shader code and
        /// the same stencil in each shader that has it.
        /// </summary>
        public Material CopyMaterial { get; private set; }

        /// <summary>
        /// True when the material shades in compute: its shader has a supported compute shader and a copy pass, its
        /// group is on, and it has no keyword that the compute form does not have.
        /// </summary>
        public bool Shades(Material material, out int copyPass)
        {
            copyPass = -1;
            ShadeShader shade = GetShader(material);
            if (shade == null || (shade.Solid && !VgCameraRenderer.SolidComputeShading && !PixelPassStripped)) return false;

            if (FindKeyword(material, shade.ResolveKeywords) != null) return false;

            // The pixel pass reads all run-time values from the material. A build keeps that pass for the materials with the
            // keyword of the values.
            if (UsesValues(shade, material) && ((!VgCameraRenderer.RuntimeValueComputeShading && !PixelPassStripped) ||
                VgMaterialValues.NeedsPixelPass(material, out _) || FindKeyword(material, shade.ValuesResolveKeywords) != null))
            {
                return false;
            }
            copyPass = material.FindPass(CopyPassName);
            return copyPass >= 0;
        }

        /// <summary>
        /// Why <see cref="Shades"/> is false for a material, for the warning in the editor (<see cref="VgPixelPassWarnings"/>).
        /// Null: the material shades in compute, or a comparison switch sends it to its pixel pass. Keep it in step with
        /// <see cref="Shades"/>.
        /// </summary>
        /// <param name="wholeShader">True when the reason applies to all materials of the shader.</param>
        public string PixelPassReason(Material material, out bool wholeShader)
        {
            ShadeShader shade = GetShader(material);
            wholeShader = shade == null;
            if (shade == null)
            {
                string path = material.GetTag(ShadeComputeTag, false, string.Empty);
                return string.IsNullOrEmpty(path)
                    ? $"its shader has no compute form (subshader tag {ShadeComputeTag})"
                    : $"the compute shader {path} is missing or has errors";
            }
            if (shade.Solid && !VgCameraRenderer.SolidComputeShading) return null;

            string keyword = FindKeyword(material, shade.ResolveKeywords);
            if (keyword != null) return $"the compute form of its shader does not have the keyword {keyword}";

            if (UsesValues(shade, material))
            {
                if (!VgCameraRenderer.RuntimeValueComputeShading) return null;
                if (VgMaterialValues.NeedsPixelPass(material, out string reason)) return reason;

                keyword = FindKeyword(material, shade.ValuesResolveKeywords);
                if (keyword != null)
                {
                    return $"the compute form of its shader does not have the keywords {keyword} and " +
                           $"{shade.ValuesKeyword.name} together";
                }
            }
            wholeShader = true;
            return material.FindPass(CopyPassName) < 0 ? $"its shader has no {CopyPassName} pass" : null;
        }

        /// <summary>
        /// Dispatches the compute shading of each bin that shades in compute (tile mode only) and binds the shade target
        /// for the copy passes. packed: the groups take the pixel lists (<see cref="VgView.RecordPixelLists"/>), else the
        /// tiles of the bin.
        /// </summary>
        public void Record(CommandBuffer cmd, VgScene scene, VgView view, int width, int height, int resolveBinId,
            int[] probeIds, Vector4[] probe, bool packed)
        {
            Record(cmd, scene, view, width, height, resolveBinId, probeIds, probe, packed, null, default, null);
        }

        /// <summary>
        /// As <see cref="Record(CommandBuffer, VgScene, VgView, int, int, int, int[], Vector4[], bool)"/>. gBuffer: the four
        /// G-buffer targets with random write access (VgCameraRenderer.DirectGBufferWrites), and depth the scene depth: the
        /// kernels write them directly and no copy pass is needed (null: the shade target and the copy pass). shadowPoses: with
        /// direct writes, the target of the shadow pose offsets (VgWind.RestShadows), or null.
        /// </summary>
        public void Record(CommandBuffer cmd, VgScene scene, VgView view, int width, int height, int resolveBinId,
            int[] probeIds, Vector4[] probe, bool packed, RenderTargetIdentifier[] gBuffer, RenderTargetIdentifier depth,
            RenderTexture shadowPoses)
        {
            bool direct = gBuffer != null;
            // The direct writes need no shade target (about 165 MB at 4K): a small one stays bound.
            EnsureTarget(direct ? 1 : width, direct ? 1 : height);
            EnsureNoGBuffer();
            _size[0] = width;
            _size[1] = height;
            _size[2] = (width + VgView.TileSize - 1) / VgView.TileSize;
            _size[3] = packed ? 1 : 0;
            System.Array.Clear(_copyMask, 0, _copyMask.Length);
            CopyMaterial = null;
            ShadeSampler.Begin(cmd);
            RecordGroupInputs(cmd);
            // Each pixel has one job, and a job reads nothing that another one writes.
            LoogaGpuOverlap.Begin(cmd);
            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                Material material = scene.GetMaterialBin(bin);
                if (material == null) continue;

                if (!Shades(material, out _)) continue;

                _copyMask[bin / CopyBinsPerFloat] |= 1 << (bin % CopyBinsPerFloat);
                if (CopyMaterial == null) CopyMaterial = material;
                // RecordGroupJobs shades the pixels of the groups.
                if (_grouped[bin]) continue;

                RecordJob(GetShader(material), material, bin);
            }
            RecordGroupJobs(cmd, view, RecordJob);
            LoogaGpuOverlap.End(cmd);
            ShadeSampler.End(cmd);
            for (int index = 0; index < _copyMask.Length; index++)
            {
                _copyBins[index / 4][index % 4] = _copyMask[index];
            }
            cmd.SetGlobalVectorArray(CopyBinsId, _copyBins);
            cmd.SetGlobalTexture(ShadeTargetId, _target);
            cmd.SetGlobalTexture(ShadeTargetLightingId, _targetLighting);

            // list: the material bin whose pixel list and dispatch the job takes, or the job of a group of materials.
            void RecordJob(ShadeShader shade, Material material, int list)
            {
                ComputeShader compute = shade.Compute;
                BindMaterial(cmd, shade, material);
                if (shade.HasAssemblies) cmd.SetKeyword(compute, shade.Assemblies, scene.AssemblyMeshCount > 0);
                for (int index = 0; index < probeIds.Length; index++)
                {
                    cmd.SetComputeVectorParam(compute, probeIds[index], probe[index]);
                }
                cmd.SetComputeIntParam(compute, resolveBinId, list);
                cmd.SetComputeIntParams(compute, ShadeSizeId, _size);
                cmd.SetComputeBufferParam(compute, shade.Kernel, VgView.PixelListDataId,
                    packed ? view.PixelListData : view.NoPixelList);
                cmd.SetComputeBufferParam(compute, shade.Kernel, VgView.PixelListId,
                    packed ? view.PixelList : view.NoPixelList);
                cmd.SetComputeTextureParam(compute, shade.Kernel, ShadeTargetId, _target);
                cmd.SetComputeTextureParam(compute, shade.Kernel, ShadeTargetLightingId, _targetLighting);
                cmd.SetComputeIntParam(compute, ShadeDirectId, direct ? 1 : 0);
                cmd.SetComputeIntParam(compute, ShadowPoseStoreId, direct && shadowPoses != null ? 1 : 0);
                cmd.SetComputeTextureParam(compute, shade.Kernel, ShadowPoseOffsetsId, shadowPoses != null ? shadowPoses : _noShadowPoses);
                for (int index = 0; index < GBufferIds.Length; index++)
                {
                    if (direct) cmd.SetComputeTextureParam(compute, shade.Kernel, GBufferIds[index], gBuffer[index]);
                    else cmd.SetComputeTextureParam(compute, shade.Kernel, GBufferIds[index], _noGBuffer);
                }
                if (direct)
                {
                    cmd.SetComputeTextureParam(compute, shade.Kernel, SceneDepthId, depth, 0, RenderTextureSubElement.Depth);
                }
                else
                {
                    cmd.SetComputeTextureParam(compute, shade.Kernel, SceneDepthId, Texture2D.blackTexture);
                }
                BindOptionalGlobals(cmd, shade);
                cmd.DispatchCompute(compute, shade.Kernel, view.BinDispatch, (uint)(list * 12));
            }
        }

        public void Dispose()
        {
            ReleaseTarget();
            ReleaseGroups();
            CoreUtils.Destroy(_black3D);
            _black3D = null;
            foreach (Texture texture in _defaultTextures.Values)
            {
                CoreUtils.Destroy(texture);
            }
            _defaultTextures.Clear();
            _layouts.Clear();
        }

        private void ReleaseTarget()
        {
            if (_target)
            {
                _target.Release();
                CoreUtils.Destroy(_target);
            }
            if (_targetLighting)
            {
                _targetLighting.Release();
                CoreUtils.Destroy(_targetLighting);
            }
            _target = null;
            _targetLighting = null;
            if (_noGBuffer)
            {
                _noGBuffer.Release();
                CoreUtils.Destroy(_noGBuffer);
            }
            _noGBuffer = null;
            if (_noShadowPoses)
            {
                _noShadowPoses.Release();
                CoreUtils.Destroy(_noShadowPoses);
            }
            _noShadowPoses = null;
        }

        private void EnsureNoGBuffer()
        {
            if (_noGBuffer) return;

            _noGBuffer = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R16G16B16A16_SFloat, 0)
            {
                enableRandomWrite = true
            })
            {
                name = "Looga VG No G-Buffer"
            };
            _noGBuffer.Create();
            _noShadowPoses = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32_UInt, 0)
            {
                enableRandomWrite = true
            })
            {
                name = "Looga VG No Shadow Poses"
            };
            _noShadowPoses.Create();
        }

        private void BindOptionalGlobals(CommandBuffer cmd, ShadeShader shade)
        {
            if (_black3D == null)
            {
                _black3D = new Texture3D(1, 1, 1, TextureFormat.RGBA32, false) { name = "Looga VG Shade Black 3D" };
                _black3D.SetPixel(0, 0, 0, Color.clear);
                _black3D.Apply(false, true);
            }
            BindOptional(cmd, shade, shade.Optional2D, Texture2D.blackTexture);
            BindOptional(cmd, shade, shade.Optional3D, _black3D);
            if (shade.OptionalArrays.Length > 0)
            {
                BindOptional(cmd, shade, shade.OptionalArrays, GetDefaultTexture(TextureDimension.Tex2DArray, "black"));
            }
        }

        private static void BindOptional(CommandBuffer cmd, ShadeShader shade, int[] ids, Texture fallback)
        {
            foreach (int id in ids)
            {
                if (Shader.GetGlobalTexture(id) != null) continue;

                cmd.SetComputeTextureParam(shade.Compute, shade.Kernel, id, fallback);
            }
        }

        // Parses the OptionalTexturesTag value ("name:2D name:3D name:2DArray ..."). An entry of another form is ignored.
        internal static void ReadOptionalTextures(string tag, out int[] optional2D, out int[] optional3D,
            out int[] optionalArrays)
        {
            var flat = new List<int>();
            var volumes = new List<int>();
            var arrays = new List<int>();
            foreach (string entry in tag.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.LastIndexOf(':');
                if (separator <= 0) continue;

                string dimension = entry.Substring(separator + 1);
                int id = Shader.PropertyToID(entry.Substring(0, separator));
                if (dimension == "2D") flat.Add(id);
                else if (dimension == "3D") volumes.Add(id);
                else if (dimension == "2DArray") arrays.Add(id);
            }
            optional2D = flat.ToArray();
            optional3D = volumes.ToArray();
            optionalArrays = arrays.ToArray();
        }

        private void EnsureTarget(int width, int height)
        {
            if (_target && _target.width == width && _target.height == height) return;

            ReleaseTarget();
            _target = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R32G32B32A32_UInt, 0)
            {
                enableRandomWrite = true
            })
            {
                name = "Looga VG Shade Target"
            };
            _target.Create();
            _targetLighting = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R32_UInt, 0)
            {
                enableRandomWrite = true
            })
            {
                name = "Looga VG Shade Target Lighting"
            };
            _targetLighting.Create();
        }

        private ShadeShader GetShader(Material material)
        {
            Shader shader = material.shader;
            if (_shaders.TryGetValue(shader, out ShadeShader shade))
            {
#if UNITY_EDITOR
                if (shade == null || shade.KeywordSpace == shader.keywordSpace) return shade;

                // The shader was imported again: its properties can be different too.
                shade = null;
                _layouts.Remove(shader);
#else
                return shade;
#endif
            }

            string path = material.GetTag(ShadeComputeTag, false, string.Empty);
            ComputeShader compute = string.IsNullOrEmpty(path) ? null : Resources.Load<ComputeShader>(path);
            if (compute != null && compute.HasKernel(KernelName))
            {
                int kernel = compute.FindKernel(KernelName);
                if (compute.IsSupported(kernel))
                {
                    var keywords = new List<LocalKeyword>();
                    LocalKeyword assemblies = compute.keywordSpace.FindKeyword(AssembliesKeyword);
                    foreach (LocalKeyword keyword in compute.keywordSpace.keywords)
                    {
                        // A global keyword keeps the global state (a local value would override it).
                        if (!keyword.isOverridable && keyword.name != AssembliesKeyword) keywords.Add(keyword);
                    }
                    shade = new ShadeShader
                    {
                        Compute = compute,
                        Kernel = kernel,
                        Keywords = keywords.ToArray(),
                        HasAssemblies = assemblies.isValid,
                        Assemblies = assemblies,
                        ResolveKeywords = ReadResolveKeywords(shader,
                            material.GetTag(UnsupportedKeywordsTag, false, string.Empty)),
                        Solid = material.GetTag(ShadeGroupTag, false, string.Empty) == SolidGroup,
                        Values = ReadMaterialValues(material.GetTag(MaterialValuesTag, false, string.Empty)),
                        ValuesResolveKeywords = ReadResolveKeywords(shader,
                            material.GetTag(ValuesUnsupportedKeywordsTag, false, string.Empty)),
#if UNITY_EDITOR
                        KeywordSpace = shader.keywordSpace
#endif
                    };
                    string valuesKeyword = material.GetTag(MaterialValuesKeywordTag, false, string.Empty);
                    if (!string.IsNullOrEmpty(valuesKeyword) && shade.Values.Length > 0)
                    {
                        shade.ValuesKeyword = new LocalKeyword(shader, valuesKeyword);
                        shade.HasValues = shade.ValuesKeyword.isValid;
                    }
                    ReadOptionalTextures(material.GetTag(OptionalTexturesTag, false, string.Empty), out shade.Optional2D,
                        out shade.Optional3D, out shade.OptionalArrays);
                }
            }
            _shaders[shader] = shade;
            return shade;
        }

        // Parses the MaterialValuesTag value ("name:2D name:Vector name:Float ..."). An entry of another form is ignored.
        internal static MaterialValue[] ReadMaterialValues(string tag)
        {
            var values = new List<MaterialValue>();
            foreach (string entry in tag.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.LastIndexOf(':');
                if (separator <= 0) continue;

                int id = Shader.PropertyToID(entry.Substring(0, separator));
                switch (entry.Substring(separator + 1))
                {
                    case "2D":
                        values.Add(new MaterialValue(id, MaterialValueType.Texture2D));
                        break;
                    case "Vector":
                        values.Add(new MaterialValue(id, MaterialValueType.Vector));
                        break;
                    case "Float":
                        values.Add(new MaterialValue(id, MaterialValueType.Float));
                        break;
                }
            }
            return values.ToArray();
        }

        // True when the material has the keyword of the run-time values of its shader on.
        private static bool UsesValues(ShadeShader shade, Material material)
        {
            return shade.HasValues && material.IsKeywordEnabled(shade.ValuesKeyword);
        }

        // The name of the first keyword that the material has on, or null.
        private static string FindKeyword(Material material, LocalKeyword[] keywords)
        {
            foreach (LocalKeyword keyword in keywords)
            {
                if (material.IsKeywordEnabled(keyword)) return keyword.name;
            }
            return null;
        }

        // Binds the run-time values of the material (VgMaterialValues). A value that the block does not hold gets zero or
        // the black texture, so a value of the material that shaded before does not stay bound.
        private static void BindValues(CommandBuffer cmd, ShadeShader shade, MaterialPropertyBlock values)
        {
            foreach (MaterialValue value in shade.Values)
            {
                switch (value.Type)
                {
                    case MaterialValueType.Texture2D:
                        Texture texture = values.HasTexture(value.Id) ? values.GetTexture(value.Id) : null;
                        cmd.SetComputeTextureParam(shade.Compute, shade.Kernel, value.Id,
                            CanBind(texture) ? texture : Texture2D.blackTexture);
                        break;
                    case MaterialValueType.Vector:
                        cmd.SetComputeVectorParam(shade.Compute, value.Id,
                            values.HasVector(value.Id) ? values.GetVector(value.Id) : Vector4.zero);
                        break;
                    case MaterialValueType.Float:
                        cmd.SetComputeFloatParam(shade.Compute, value.Id,
                            values.HasFloat(value.Id) ? values.GetFloat(value.Id) : 0f);
                        break;
                }
            }
        }

        // A dispatch must not read an invalid resource: a texture that its owner destroyed, a texture of another
        // dimension, or a render texture without its GPU resource gets the black texture.
        private static bool CanBind(Texture texture)
        {
            return texture != null && texture.dimension == TextureDimension.Tex2D &&
                   (texture is not RenderTexture target || target.IsCreated());
        }

        // The keywords of an UnsupportedKeywordsTag or ValuesUnsupportedKeywordsTag value that the shader has.
        private static LocalKeyword[] ReadResolveKeywords(Shader shader, string tag)
        {
            var keywords = new List<LocalKeyword>();
            foreach (string name in tag.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
            {
                LocalKeyword keyword = shader.keywordSpace.FindKeyword(name);
                if (keyword.isValid) keywords.Add(keyword);
            }
            return keywords.ToArray();
        }

        private void BindMaterial(CommandBuffer cmd, ShadeShader shade, Material material)
        {
            ComputeShader compute = shade.Compute;
            MaterialLayout layout = GetLayout(material.shader);
            if (VgCameraRenderer.OneCallMaterialBinding)
            {
                // One native call binds the values and the textures of the material, as a material gives them to a pixel
                // shader. An unassigned texture then gets the default of its property: a dispatch fails when a texture
                // that it reads is not set.
                cmd.SetComputeParamsFromMaterial(compute, shade.Kernel, material);
                foreach (int index in layout.Textures)
                {
                    Texture fallback = layout.Defaults[index];
                    if (fallback == null || material.GetTexture(layout.Ids[index]) != null) continue;

                    cmd.SetComputeTextureParam(compute, shade.Kernel, layout.Ids[index], fallback);
                    cmd.SetComputeVectorParam(compute, layout.TexelSizeIds[index], new Vector4(1f / fallback.width,
                        1f / fallback.height, fallback.width, fallback.height));
                }
                BindKeywordsAndValues(cmd, shade, material);
                return;
            }
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            for (int index = 0; index < layout.Ids.Length; index++)
            {
                int id = layout.Ids[index];
                switch (layout.Types[index])
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        cmd.SetComputeFloatParam(compute, id, material.GetFloat(id));
                        break;
                    case ShaderPropertyType.Int:
                        cmd.SetComputeIntParam(compute, id, material.GetInteger(id));
                        break;
                    case ShaderPropertyType.Color:
                        // A material converts its colors to linear for the shader (except [Gamma] properties).
                        Color color = material.GetColor(id);
                        cmd.SetComputeVectorParam(compute, id, linear && !layout.Gamma[index] ? color.linear : color);
                        break;
                    case ShaderPropertyType.Vector:
                        cmd.SetComputeVectorParam(compute, id, material.GetVector(id));
                        break;
                    case ShaderPropertyType.Texture:
                        Texture texture = material.GetTexture(id);
                        if (texture == null) texture = layout.Defaults[index];
                        if (texture == null) break;

                        cmd.SetComputeTextureParam(compute, shade.Kernel, id, texture);
                        if (layout.ScaleOffsetIds[index] != 0)
                        {
                            Vector2 scale = material.GetTextureScale(id);
                            Vector2 offset = material.GetTextureOffset(id);
                            cmd.SetComputeVectorParam(compute, layout.ScaleOffsetIds[index],
                                new Vector4(scale.x, scale.y, offset.x, offset.y));
                        }
                        cmd.SetComputeVectorParam(compute, layout.TexelSizeIds[index], new Vector4(1f / texture.width,
                            1f / texture.height, texture.width, texture.height));
                        break;
                }
            }
            BindKeywordsAndValues(cmd, shade, material);
        }

        // The run-time values of the material (VgMaterialValues) and the local keywords of the compute shader.
        private void BindKeywordsAndValues(CommandBuffer cmd, ShadeShader shade, Material material)
        {
            if (UsesValues(shade, material))
            {
                BindValues(cmd, shade, VgMaterialValues.TryGet(material, out MaterialPropertyBlock values) ? values : NoValues);
            }
            foreach (LocalKeyword keyword in shade.Keywords)
            {
                cmd.SetKeyword(shade.Compute, keyword, material.IsKeywordEnabled(keyword.name));
            }
        }

        private MaterialLayout GetLayout(Shader shader)
        {
            if (_layouts.TryGetValue(shader, out MaterialLayout layout)) return layout;

            int count = shader.GetPropertyCount();
            layout = new MaterialLayout
            {
                Ids = new int[count],
                Types = new ShaderPropertyType[count],
                Gamma = new bool[count],
                ScaleOffsetIds = new int[count],
                TexelSizeIds = new int[count],
                Defaults = new Texture[count]
            };
            var textures = new List<int>();
            for (int index = 0; index < count; index++)
            {
                string name = shader.GetPropertyName(index);
                ShaderPropertyFlags flags = shader.GetPropertyFlags(index);
                layout.Ids[index] = shader.GetPropertyNameId(index);
                layout.Types[index] = shader.GetPropertyType(index);
                layout.Gamma[index] = (flags & ShaderPropertyFlags.Gamma) != 0;
                if (layout.Types[index] != ShaderPropertyType.Texture) continue;

                textures.Add(index);
                if ((flags & ShaderPropertyFlags.NoScaleOffset) == 0)
                {
                    layout.ScaleOffsetIds[index] = Shader.PropertyToID(name + "_ST");
                }
                layout.TexelSizeIds[index] = Shader.PropertyToID(name + "_TexelSize");
                TextureDimension dimension = shader.GetPropertyTextureDimension(index);
                string defaultName = shader.GetPropertyTextureDefaultName(index);
                if (dimension == TextureDimension.Tex2D)
                {
                    layout.Defaults[index] = defaultName switch
                    {
                        "white" => Texture2D.whiteTexture,
                        "black" => Texture2D.blackTexture,
                        "bump" => Texture2D.normalTexture,
                        "linearGray" => Texture2D.linearGrayTexture,
                        "red" => Texture2D.redTexture,
                        _ => Texture2D.grayTexture
                    };
                }
                else if (dimension is TextureDimension.Tex3D or TextureDimension.Tex2DArray)
                {
                    layout.Defaults[index] = GetDefaultTexture(dimension, defaultName);
                }
            }
            layout.Textures = textures.ToArray();
            _layouts[shader] = layout;
            return layout;
        }

        // A 1 x 1 texture for an unset 3D or 2D array material property: white, black (zero, as Texture2D.blackTexture)
        // or grey by its default name. A compute dispatch fails when a texture that it reads is not set.
        private Texture GetDefaultTexture(TextureDimension dimension, string defaultName)
        {
            Color color = defaultName switch
            {
                "white" => Color.white,
                "black" => Color.clear,
                _ => new Color(0.5f, 0.5f, 0.5f, 0.5f)
            };
            string key = color == Color.white ? "white" : color == Color.clear ? "black" : "grey";
            if (_defaultTextures.TryGetValue((dimension, key), out Texture texture)) return texture;

            if (dimension == TextureDimension.Tex3D)
            {
                var volume = new Texture3D(1, 1, 1, TextureFormat.RGBA32, false)
                {
                    name = "Looga VG Shade Default 3D " + key
                };
                volume.SetPixel(0, 0, 0, color);
                volume.Apply(false, true);
                texture = volume;
            }
            else
            {
                var array = new Texture2DArray(1, 1, 1, TextureFormat.RGBA32, false)
                {
                    name = "Looga VG Shade Default 2D Array " + key
                };
                array.SetPixels(new[] { color }, 0);
                array.Apply(false, true);
                texture = array;
            }
            // A scene load in the editor destroys the other textures.
            texture.hideFlags = HideFlags.HideAndDontSave;
            _defaultTextures[(dimension, key)] = texture;
            return texture;
        }
    }
}
