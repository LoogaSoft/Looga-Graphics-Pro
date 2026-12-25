using System;
using System.Collections.Generic;
using UnityEngine;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>The value type that a property rule copies.</summary>
    public enum LoogaPropertyKind
    {
        Texture,
        Color,
        Float,
        Vector
    }

    /// <summary>
    /// Copies one source material property to one target material property. Float values become
    /// value * Scale + Offset. Color and vector values are multiplied by Scale. A texture rule also copies the
    /// tiling and offset.
    /// </summary>
    [Serializable]
    public struct LoogaPropertyRule
    {
        public string Source;
        public string Target;
        public LoogaPropertyKind Kind;
        public float Scale;
        public float Offset;

        public LoogaPropertyRule(string source, string target, LoogaPropertyKind kind, float scale = 1f, float offset = 0f)
        {
            Source = source;
            Target = target;
            Kind = kind;
            Scale = scale;
            Offset = offset;
        }
    }

    /// <summary>The value type that a constant rule writes.</summary>
    public enum LoogaConstantKind
    {
        Float,
        Color,
        Keyword,
        Texture
    }

    /// <summary>Writes a fixed value to the target material: a float, a color, a keyword state, or a texture.</summary>
    [Serializable]
    public struct LoogaConstantRule
    {
        public string Target;
        public LoogaConstantKind Kind;
        public float Value;
        public Color Color;
        public Texture Texture;

        public static LoogaConstantRule FloatValue(string target, float value)
        {
            return new LoogaConstantRule { Target = target, Kind = LoogaConstantKind.Float, Value = value };
        }

        public static LoogaConstantRule ColorValue(string target, Color color)
        {
            return new LoogaConstantRule { Target = target, Kind = LoogaConstantKind.Color, Color = color };
        }

        public static LoogaConstantRule Keyword(string keyword, bool enabled)
        {
            return new LoogaConstantRule { Target = keyword, Kind = LoogaConstantKind.Keyword, Value = enabled ? 1f : 0f };
        }

        public static LoogaConstantRule TextureValue(string target, Texture texture)
        {
            return new LoogaConstantRule { Target = target, Kind = LoogaConstantKind.Texture, Texture = texture };
        }
    }

    /// <summary>The source of the pixels of a texture bake.</summary>
    public enum LoogaBakeMode
    {
        // A full-screen pass of the bake shader reads the copied source textures.
        BakeShader,
        // The Meta pass of the source material draws the meshes in UV0 space (Unreal material baking).
        SourceMetaPass,
        // The bake shader draws the meshes in UV0 space and writes a vertex attribute.
        MeshAttribute
    }

    /// <summary>The vertex attribute that a mesh attribute bake reads.</summary>
    public enum LoogaMeshAttribute
    {
        Color,
        UV1,
        UV2,
        UV3
    }

    /// <summary>
    /// Renders a new texture for one target property. The texture has the size of the source texture named by
    /// SizeSource (256 without it). BakeShader mode: the inputs copy source values to the bake material. SourceMetaPass
    /// mode: the bake draws a copy of the source material, and the inputs and constants change that copy. MeshAttribute
    /// mode: the bake shader writes the attribute with the channel weights and remaps of the constants.
    /// </summary>
    [Serializable]
    public struct LoogaTextureBake
    {
        public string Target;
        [Tooltip("BakeShader: a full-screen bake pass. SourceMetaPass and MeshAttribute draw the meshes of the material.")]
        public LoogaBakeMode Mode;
        public Shader Shader;
        public int Pass;
        public string SizeSource;
        [Tooltip("On for data textures (masks, packed channels). Off for color textures.")]
        public bool Linear;
        [Tooltip("MeshAttribute mode: the vertex attribute that the channel weights read.")]
        public LoogaMeshAttribute Attribute;
        [Tooltip("SourceMetaPass mode: the source texture whose alpha becomes the bake alpha. Empty: alpha 1.")]
        public string AlphaSource;
        public List<LoogaPropertyRule> Inputs;
        public List<LoogaConstantRule> Constants;

        /// <summary>True when the bake draws the meshes of the material.</summary>
        public bool DrawsMeshes => Mode != LoogaBakeMode.BakeShader;
    }

    /// <summary>The rule that says when a source material moves its vertices.</summary>
    public enum LoogaMotionMode
    {
        Never,
        KeywordOn,
        FloatNotZero,
        Always
    }

    /// <summary>
    /// The saved migration of one source shader to one Looga shader: property rules, constants, texture bakes, and
    /// the motion rule. LoogaMaterialMigrator reads the profile. The profile changes no asset by itself.
    /// </summary>
    [CreateAssetMenu(menuName = "Looga/Material Migration Profile", fileName = "Material Migration Profile")]
    public sealed class LoogaMaterialProfile : ScriptableObject
    {
        [Header("Shaders")]
        [Tooltip("The shader of the materials that this profile migrates.")]
        [SerializeField] private Shader _sourceShader;
        [Tooltip("The Looga shader of the new materials.")]
        [SerializeField] private Shader _targetShader;

        [Header("Rules")]
        [SerializeField] private List<LoogaPropertyRule> _properties = new();
        [SerializeField] private List<LoogaConstantRule> _constants = new();
        [SerializeField] private List<LoogaTextureBake> _bakes = new();
        [Tooltip("Keywords that the new material copies from the source material (on or off).")]
        [SerializeField] private List<string> _copiedKeywords = new();

        [Header("Motion")]
        [Tooltip("When the source material moves its vertices. A moving material needs a Looga wind skeleton.")]
        [SerializeField] private LoogaMotionMode _motionMode = LoogaMotionMode.Never;
        [Tooltip("The keyword or float property of the motion rule.")]
        [SerializeField] private string _motionProperty;

        [Header("UV Region")]
        [Tooltip("Empty: the textures cover the full UV square. Else the bakes cover only the UV0 area of the meshes, " +
                 "the copied textures are cut to that area, and this target texture gets its tiling and offset.")]
        [SerializeField] private string _uvRegionProperty;
        [Tooltip("Margin around the UV0 area of the meshes, in texels of the largest source texture.")]
        [SerializeField] private int _uvRegionMargin = 8;

        [Header("Ignored")]
        [Tooltip("Source properties that the report does not list as lost (editor state, hidden values).")]
        [SerializeField] private List<string> _ignoredProperties = new();

        public Shader SourceShader => _sourceShader;
        public Shader TargetShader => _targetShader;
        public List<LoogaPropertyRule> Properties => _properties;
        public List<LoogaConstantRule> Constants => _constants;
        public List<LoogaTextureBake> Bakes => _bakes;
        public List<string> CopiedKeywords => _copiedKeywords;
        public List<string> IgnoredProperties => _ignoredProperties;
        public LoogaMotionMode MotionMode => _motionMode;
        public string MotionProperty => _motionProperty;
        public string UvRegionProperty => _uvRegionProperty;
        public int UvRegionMargin => _uvRegionMargin;
        public bool UsesUvRegion => !string.IsNullOrEmpty(_uvRegionProperty);

        /// <summary>Creates a profile in memory. Save it with AssetDatabase.CreateAsset to keep it.</summary>
        public static LoogaMaterialProfile Create(Shader source, Shader target)
        {
            var profile = CreateInstance<LoogaMaterialProfile>();
            profile._sourceShader = source;
            profile._targetShader = target;
            return profile;
        }

        /// <summary>Sets the motion rule.</summary>
        public void SetMotion(LoogaMotionMode mode, string property)
        {
            _motionMode = mode;
            _motionProperty = property;
        }

        /// <summary>
        /// Cuts the textures to the UV0 area of the meshes. The target texture property gets the area transform.
        /// </summary>
        public void SetUvRegion(string property, int margin)
        {
            _uvRegionProperty = property;
            _uvRegionMargin = margin;
        }

        /// <summary>True when a bake or the UV region needs the meshes that use the material.</summary>
        public bool NeedsMeshes()
        {
            if (UsesUvRegion) return true;
            foreach (LoogaTextureBake bake in _bakes)
            {
                if (bake.DrawsMeshes) return true;
            }
            return false;
        }

        /// <summary>True when the profile migrates materials of this shader.</summary>
        public bool Accepts(Material material)
        {
            return material != null && _sourceShader != null && material.shader == _sourceShader;
        }

        /// <summary>True when the source material moves its vertices by the motion rule.</summary>
        public bool Moves(Material material)
        {
            switch (_motionMode)
            {
                case LoogaMotionMode.Always:
                    return true;
                case LoogaMotionMode.KeywordOn:
                    return material.IsKeywordEnabled(_motionProperty);
                case LoogaMotionMode.FloatNotZero:
                    return material.HasFloat(_motionProperty) && material.GetFloat(_motionProperty) != 0f;
                default:
                    return false;
            }
        }
    }
}
