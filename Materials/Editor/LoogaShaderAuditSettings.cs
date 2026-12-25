using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LoogaSoft.Materials.Editor
{
    /// <summary>
    /// The project settings of the Looga shader audit: the shaders and objects that are outside the contract, and
    /// whether a failure stops a player build. The audit uses the first settings asset in the project.
    /// </summary>
    [CreateAssetMenu(menuName = "Looga/Shader Audit Settings", fileName = "Looga Shader Audit Settings")]
    public sealed class LoogaShaderAuditSettings : ScriptableObject
    {
        [Tooltip("Shaders outside the contract, for example water, terrain, particles and debug shaders.")]
        [SerializeField] private List<Shader> _exemptShaders = new();
        [Tooltip("Hierarchy paths outside the contract, for example editor helpers. A path also exempts its children.")]
        [SerializeField] private List<string> _exemptPaths = new();
        [Tooltip("Off: a failure writes a warning during a player build. On: a failure stops the build.")]
        [SerializeField] private bool _failBuild;

        public IReadOnlyList<Shader> ExemptShaders => _exemptShaders;
        public IReadOnlyList<string> ExemptPaths => _exemptPaths;
        public bool FailBuild => _failBuild;

        /// <summary>The first settings asset in the project, or null.</summary>
        public static LoogaShaderAuditSettings Find()
        {
            string guid = AssetDatabase.FindAssets("t:" + nameof(LoogaShaderAuditSettings)).FirstOrDefault();
            return guid == null ? null : AssetDatabase.LoadAssetAtPath<LoogaShaderAuditSettings>(AssetDatabase.GUIDToAssetPath(guid));
        }

        /// <summary>True when the shader is outside the contract.</summary>
        public bool IsExempt(Shader shader)
        {
            return shader != null && _exemptShaders.Contains(shader);
        }

        /// <summary>True when the hierarchy path or one of its parents is outside the contract.</summary>
        public bool IsExempt(string path)
        {
            foreach (string exempt in _exemptPaths)
            {
                if (string.IsNullOrEmpty(exempt)) continue;
                if (path == exempt || path.StartsWith(exempt + "/", System.StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }
}
