using System.IO;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Atmosphere.Editor
{
    /// <summary>
    /// Recipe for the surface map of a gas giant: cloud bands, turbulence, streaks, a storm and the poles. The bake
    /// writes a picture next to this asset. A sky body uses the picture, so the pattern costs one texture read at run time.
    /// </summary>
    [CreateAssetMenu(fileName = "Gas Giant Surface", menuName = "LoogaSoft/Atmosphere/Looga Gas Giant Surface")]
    public sealed class LoogaGasGiantSurface : ScriptableObject
    {
        [Header("Colors")]
        [Tooltip("Light bands.")]
        [ColorUsage(false, false)]
        public Color zoneColor = new Color(0.96f, 0.9f, 0.78f);

        [Tooltip("Dark bands.")]
        [ColorUsage(false, false)]
        public Color beltColor = new Color(0.62f, 0.48f, 0.38f);

        [Tooltip("Colour of a few chosen bands.")]
        [ColorUsage(false, false)]
        public Color accentColor = new Color(0.4f, 0.62f, 0.68f);

        [ColorUsage(false, false)]
        public Color polarColor = new Color(0.55f, 0.62f, 0.7f);

        [Tooltip("Share of the light that the surface reflects.")]
        [Range(0f, 0.75f)]
        public float albedo = 0.55f;

        [Header("Pattern")]
        [Range(2f, 30f)]
        public float bandCount = 18f;

        [Range(0f, 1f)]
        public float turbulence = 0.4f;

        [Range(0f, 1f)]
        public float streaks = 0.4f;

        [Range(0f, 1f)]
        public float stormStrength = 0.7f;

        [Tooltip("Turns the pattern around the axis, in degrees.")]
        [Range(-180f, 180f)]
        public float longitude;

        [Header("Picture")]
        [Tooltip("Height in texels. The bands are fine from pole to pole and smooth around the planet, so the picture is " +
            "taller than it is wide.")]
        [Range(256, 4096)]
        public int height = 4096;

        [Range(128, 4096)]
        public int width = 1024;

        /// <summary>Renders the surface map and saves it as a PNG next to this asset. Returns the imported texture.</summary>
        public Texture2D Bake()
        {
            string path = Path.ChangeExtension(AssetDatabase.GetAssetPath(this), null) + " Map.png";
            var material = new Material(Shader.Find("Hidden/Looga/Gas Giant Bake")) { hideFlags = HideFlags.HideAndDontSave };
            material.SetVector("_ZoneColor", zoneColor.linear);
            material.SetVector("_BeltColor", beltColor.linear);
            material.SetVector("_AccentColor", accentColor.linear);
            material.SetVector("_PolarColor", polarColor.linear);
            material.SetVector("_Pattern", new Vector4(bandCount, turbulence, streaks, stormStrength));
            material.SetVector("_Surface", new Vector4(albedo, longitude * Mathf.Deg2Rad, 0f, 0f));
            RenderTexture target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.sRGB);
            RenderTexture previous = RenderTexture.active;
            var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
            try
            {
                Graphics.Blit(null, target, material);
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                File.WriteAllBytes(path, picture.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                DestroyImmediate(picture);
                DestroyImmediate(material);
            }

            AssetDatabase.ImportAsset(path);
            SetImportSettings(path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        private void SetImportSettings(string path)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.sRGBTexture = true;
            importer.alphaSource = TextureImporterAlphaSource.None;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = 4096;
            importer.textureCompression = TextureImporterCompression.CompressedHQ;
            importer.mipmapEnabled = true;
            importer.streamingMipmaps = false;
            importer.wrapModeU = TextureWrapMode.Repeat;
            importer.wrapModeV = TextureWrapMode.Clamp;
            importer.filterMode = FilterMode.Trilinear;
            importer.anisoLevel = 8;
            importer.SaveAndReimport();
        }
    }

    /// <summary>Adds the bake button to the gas giant recipe.</summary>
    [CustomEditor(typeof(LoogaGasGiantSurface))]
    internal sealed class LoogaGasGiantSurfaceEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            EditorGUILayout.Space();
            if (GUILayout.Button("Bake Surface Map"))
            {
                EditorGUIUtility.PingObject(((LoogaGasGiantSurface)target).Bake());
            }
        }
    }
}
