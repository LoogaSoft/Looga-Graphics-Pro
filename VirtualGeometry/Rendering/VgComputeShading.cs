using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LoogaSoft.VirtualGeometry
{
    // Compute shading of the virtual geometry material bins. As Unreal 5.4 shades Nanite materials in compute for each
    // shading bin, a material whose shader names a compute shader in its subshader tag "VgShadeCompute" (a Resources
    // path, kernel VgShadeTiles) shades the pixels of its bin with one 8 x 8 group for each tile of the bin
    // (LoogaVgClassify.compute _VgBinDispatch). The material values go to the compute shader by name: a compute shader
    // reads global shader properties and the members of its named constant buffers (UnityPerMaterial).
    // The kernel writes the G-buffer values to the shade target (20 bytes for each pixel, LoogaFoliageVgShadeTarget.hlsl):
    // URP G-buffer targets have no random write access. The "VgShadeCopy" pass of the material then draws the tiles of the
    // bin as the VgResolve pass does (depth test, stencil) and copies the values into the G-buffer.
    internal sealed class VgComputeShading
    {
        internal const string ShadeComputeTag = "VgShadeCompute";
        // The globals that the compute form reads and that a feature sets only while it is on: "name:2D name:3D ...".
        internal const string OptionalTexturesTag = "VgShadeOptionalTextures";
        internal const string CopyPassName = VgMaterials.ShadeCopyPassName;
        private const string KernelName = "VgShadeTiles";
        private const string SampleName = "Looga VG Shade";

        private static readonly int ShadeTargetId = Shader.PropertyToID("_VgShadeTarget");
        private static readonly int ShadeTargetLightingId = Shader.PropertyToID("_VgShadeTargetLighting");
        private static readonly int ShadeSizeId = Shader.PropertyToID("_VgShadeSize");

        // The global keywords of G-buffer inputs and outputs that the compute kernels do not have: with one of them on,
        // the bins draw their VgResolve pass.
        private static readonly GlobalKeyword[] UnsupportedKeywords =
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
            // The optional globals of the material shader (OptionalTexturesTag), 2D and 3D.
            public int[] Optional2D;
            public int[] Optional3D;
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
        }

        private readonly Dictionary<Shader, ShadeShader> _shaders = new();
        private readonly Dictionary<Shader, MaterialLayout> _layouts = new();
        private readonly int[] _size = new int[4];
        private RenderTexture _target;
        private RenderTexture _targetLighting;

        // A compute dispatch fails when a texture it reads was never set (a pixel shader takes a default). The material
        // shader lists the globals that its feature owners set only while the feature is on (OptionalTexturesTag); the
        // material samples them only then, so a dispatch binds a black texture for each one that is not set. The owners
        // set them with Shader.SetGlobalTexture, so Shader.GetGlobalTexture sees them.
        private Texture3D _black3D;

        /// <summary>
        /// True when the compute kernels cover the G-buffer inputs and outputs of this frame (no unsupported keyword).
        /// </summary>
        public static bool Supported
        {
            get
            {
                foreach (GlobalKeyword keyword in UnsupportedKeywords)
                {
                    if (Shader.IsKeywordEnabled(keyword)) return false;
                }
                return true;
            }
        }

        /// <summary>True when the material shades in compute: its shader has a supported compute shader and a copy pass.</summary>
        public bool Shades(Material material, out int copyPass)
        {
            copyPass = GetShader(material) != null ? material.FindPass(CopyPassName) : -1;
            return copyPass >= 0;
        }

        /// <summary>
        /// Dispatches the compute shading of each bin that shades in compute (tile mode only) and binds the shade target
        /// for the copy passes.
        /// </summary>
        public void Record(CommandBuffer cmd, VgScene scene, VgView view, int width, int height, int resolveBinId,
            int[] probeIds, Vector4[] probe)
        {
            EnsureTarget(width, height);
            _size[0] = width;
            _size[1] = height;
            _size[2] = (width + VgView.TileSize - 1) / VgView.TileSize;
            cmd.BeginSample(SampleName);
            for (int bin = 0; bin < scene.MaterialBinSlots; bin++)
            {
                Material material = scene.GetMaterialBin(bin);
                if (material == null) continue;

                if (!Shades(material, out _)) continue;

                ShadeShader shade = GetShader(material);
                ComputeShader compute = shade.Compute;
                BindMaterial(cmd, shade, material);
                for (int index = 0; index < probeIds.Length; index++)
                {
                    cmd.SetComputeVectorParam(compute, probeIds[index], probe[index]);
                }
                cmd.SetComputeIntParam(compute, resolveBinId, bin);
                cmd.SetComputeIntParams(compute, ShadeSizeId, _size);
                cmd.SetComputeTextureParam(compute, shade.Kernel, ShadeTargetId, _target);
                cmd.SetComputeTextureParam(compute, shade.Kernel, ShadeTargetLightingId, _targetLighting);
                BindOptionalGlobals(cmd, shade);
                cmd.DispatchCompute(compute, shade.Kernel, view.BinDispatch, (uint)(bin * 12));
            }
            cmd.EndSample(SampleName);
            cmd.SetGlobalTexture(ShadeTargetId, _target);
            cmd.SetGlobalTexture(ShadeTargetLightingId, _targetLighting);
        }

        public void Dispose()
        {
            ReleaseTarget();
            CoreUtils.Destroy(_black3D);
            _black3D = null;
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
        }

        private static void BindOptional(CommandBuffer cmd, ShadeShader shade, int[] ids, Texture fallback)
        {
            foreach (int id in ids)
            {
                if (Shader.GetGlobalTexture(id) != null) continue;

                cmd.SetComputeTextureParam(shade.Compute, shade.Kernel, id, fallback);
            }
        }

        // Parses the OptionalTexturesTag value ("name:2D name:3D ..."). An entry of another form is ignored.
        internal static void ReadOptionalTextures(string tag, out int[] optional2D, out int[] optional3D)
        {
            var flat = new List<int>();
            var volumes = new List<int>();
            foreach (string entry in tag.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = entry.LastIndexOf(':');
                if (separator <= 0) continue;

                string dimension = entry.Substring(separator + 1);
                int id = Shader.PropertyToID(entry.Substring(0, separator));
                if (dimension == "2D") flat.Add(id);
                else if (dimension == "3D") volumes.Add(id);
            }
            optional2D = flat.ToArray();
            optional3D = volumes.ToArray();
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
            if (_shaders.TryGetValue(shader, out ShadeShader shade)) return shade;

            string path = material.GetTag(ShadeComputeTag, false, string.Empty);
            ComputeShader compute = string.IsNullOrEmpty(path) ? null : Resources.Load<ComputeShader>(path);
            if (compute != null && compute.HasKernel(KernelName))
            {
                int kernel = compute.FindKernel(KernelName);
                if (compute.IsSupported(kernel))
                {
                    var keywords = new List<LocalKeyword>();
                    foreach (LocalKeyword keyword in compute.keywordSpace.keywords)
                    {
                        // A global keyword keeps the global state (a local value would override it).
                        if (!keyword.isOverridable) keywords.Add(keyword);
                    }
                    shade = new ShadeShader { Compute = compute, Kernel = kernel, Keywords = keywords.ToArray() };
                    ReadOptionalTextures(material.GetTag(OptionalTexturesTag, false, string.Empty), out shade.Optional2D,
                        out shade.Optional3D);
                }
            }
            _shaders[shader] = shade;
            return shade;
        }

        private void BindMaterial(CommandBuffer cmd, ShadeShader shade, Material material)
        {
            ComputeShader compute = shade.Compute;
            MaterialLayout layout = GetLayout(material.shader);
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
            foreach (LocalKeyword keyword in shade.Keywords)
            {
                cmd.SetKeyword(compute, keyword, material.IsKeywordEnabled(keyword.name));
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
            for (int index = 0; index < count; index++)
            {
                string name = shader.GetPropertyName(index);
                ShaderPropertyFlags flags = shader.GetPropertyFlags(index);
                layout.Ids[index] = shader.GetPropertyNameId(index);
                layout.Types[index] = shader.GetPropertyType(index);
                layout.Gamma[index] = (flags & ShaderPropertyFlags.Gamma) != 0;
                if (layout.Types[index] != ShaderPropertyType.Texture) continue;

                if ((flags & ShaderPropertyFlags.NoScaleOffset) == 0)
                {
                    layout.ScaleOffsetIds[index] = Shader.PropertyToID(name + "_ST");
                }
                layout.TexelSizeIds[index] = Shader.PropertyToID(name + "_TexelSize");
                if (shader.GetPropertyTextureDimension(index) == TextureDimension.Tex2D)
                {
                    layout.Defaults[index] = shader.GetPropertyTextureDefaultName(index) switch
                    {
                        "white" => Texture2D.whiteTexture,
                        "black" => Texture2D.blackTexture,
                        "bump" => Texture2D.normalTexture,
                        "linearGray" => Texture2D.linearGrayTexture,
                        "red" => Texture2D.redTexture,
                        _ => Texture2D.grayTexture
                    };
                }
            }
            _layouts[shader] = layout;
            return layout;
        }
    }
}
