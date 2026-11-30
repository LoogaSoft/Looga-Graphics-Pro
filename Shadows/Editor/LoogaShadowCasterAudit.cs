using System.Collections.Generic;
using System.Linq;
using System.Text;
using LoogaSoft.Instancing;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Shadows.Editor
{
    /// <summary>The class of a shadow caster in <see cref="LoogaShadowCasterAudit"/>.</summary>
    public enum LoogaShadowCasterClass
    {
        /// <summary>Another system draws it (forceRenderingOff), for example a Looga Instancing source.</summary>
        DrawnElsewhere,
        /// <summary>A static shadow caster: the cached levels keep it (flag, static batch or generator).</summary>
        Static,
        /// <summary>The automatic caster tracking marked it static while it rests.</summary>
        TrackedStatic,
        /// <summary>The automatic caster tracking sees it move: drawn each frame until it rests.</summary>
        Moving,
        /// <summary>A material moves vertices (wind): drawn each frame by rule.</summary>
        Wind,
        /// <summary>A skinned mesh, particles, a trail or a line: drawn each frame by rule.</summary>
        Animated,
        /// <summary>A plain scene renderer in Edit mode while the automatic tracking is not active.</summary>
        UntrackedEditMode,
        /// <summary>Drawn each frame although nothing makes it dynamic: its shadow could stay cached.</summary>
        NoReason
    }

    /// <summary>The result of <see cref="LoogaShadowCasterAudit.Run"/>.</summary>
    public sealed class LoogaShadowCasterAuditResult
    {
        /// <summary>Shadow-casting renderers by class.</summary>
        public readonly Dictionary<LoogaShadowCasterClass, int> Renderers = new();

        /// <summary>Renderers and terrains without a reason to be dynamic, with their hierarchy paths.</summary>
        public readonly List<string> Offenders = new();

        /// <summary>
        /// Looga Instancing prototypes with shadows: static, wind (static with shader motion, or FreezeBeyond), animated
        /// (Shadow Motion Animated), moving, no reason.
        /// </summary>
        public int StaticPrototypes;
        public int WindPrototypes;
        public int AnimatedPrototypes;
        public int MovingPrototypes;
        public int NoReasonPrototypes;

        /// <summary>Unity terrains that draw their heightmap shadows (dynamic casters for the engine).</summary>
        public int NativeTerrains;

        /// <summary>
        /// Casters whose shader has no LoogaShadowPages pass, by shader name. With virtual shadow pages, Looga Shadows
        /// draws them through its compatibility path (a scratch target that it then copies into the pages). Not offenders.
        /// </summary>
        public readonly Dictionary<string, LoogaShadowCompatibilityCasters> CompatibilityCasters = new();

        /// <summary>True when the offenders are not more than the allowed count.</summary>
        public bool Passed;

        /// <summary>A text report.</summary>
        public string Report;

        /// <summary>The number of casters without a reason (renderers, prototypes and native terrains).</summary>
        public int OffenderCount => Count(LoogaShadowCasterClass.NoReason) + NoReasonPrototypes + NativeTerrains;

        /// <summary>The number of renderers of a class.</summary>
        public int Count(LoogaShadowCasterClass casterClass)
        {
            return Renderers.TryGetValue(casterClass, out int count) ? count : 0;
        }
    }

    /// <summary>The casters of one shader on the compatibility path of the shadow pages.</summary>
    public sealed class LoogaShadowCompatibilityCasters
    {
        /// <summary>Scene and generated renderers (one per renderer and material slot).</summary>
        public int Renderers;

        /// <summary>Resident Looga Instancing instances of prototype parts.</summary>
        public int Instances;

        /// <summary>The triangles of all of them (LOD 0 for Looga Instancing).</summary>
        public long Triangles;
    }

    /// <summary>
    /// Lists every shadow caster of the open scenes, hidden and generated objects included, by why it is static or
    /// dynamic for the cached shadow levels. A caster drawn each frame without a reason (not moving, no wind, no
    /// animation) is an offender: its shadow could stay cached. Use it as a regression check after a new generator or
    /// content import. Without an active automatic caster tracking, Edit mode lists plain scene renderers as
    /// untracked.
    /// </summary>
    public static class LoogaShadowCasterAudit
    {
        private const int ListedOffenders = 20;

        private static readonly List<Material> s_Materials = new();
        private static readonly List<(Material Material, int Triangles)> s_Parts = new();

        [MenuItem("LoogaSoft/Graphics Pro/Shadows/Caster Audit", priority = 24)]
        private static void RunFromMenu()
        {
            LoogaShadowCasterAuditResult result = Run();
            if (result.Passed)
                Debug.Log(result.Report);
            else
                Debug.LogWarning(result.Report);
        }

        /// <summary>Audits the open scenes. Passed: at most <paramref name="allowedOffenders"/> offenders.</summary>
        public static LoogaShadowCasterAuditResult Run(int allowedOffenders = 0)
        {
            var result = new LoogaShadowCasterAuditResult();
            LoogaShadowRendererSource source = LoogaShadowCasterTracking.Source;
            var offenders = new List<string>();
            foreach (Renderer renderer in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (!IsAudited(renderer))
                    continue;

                LoogaShadowCasterClass casterClass = Classify(renderer, source);
                result.Renderers.TryGetValue(casterClass, out int count);
                result.Renderers[casterClass] = count + 1;
                // Looga Instancing draws the sources that it hides (AuditPrototypes counts their parts).
                if (casterClass != LoogaShadowCasterClass.DrawnElsewhere)
                    AddCompatibilityRenderer(result, renderer);
                if (casterClass == LoogaShadowCasterClass.NoReason)
                    offenders.Add(PathOf(renderer.transform) + " (" + renderer.GetType().Name + ")");
            }

            foreach (UnityEngine.Terrain terrain in UnityEngine.Terrain.activeTerrains)
            {
                if (!terrain.drawHeightmap || terrain.shadowCastingMode == ShadowCastingMode.Off)
                    continue;

                result.NativeTerrains++;
                offenders.Add(PathOf(terrain.transform) + " (Terrain, native heightmap shadows)");
            }

            AuditPrototypes(result, offenders);
            result.Offenders.AddRange(offenders.OrderBy(item => item));
            result.Passed = result.OffenderCount <= allowedOffenders;
            result.Report = Describe(result, source != null);
            return result;
        }

        // Active, enabled, shadow-casting renderers of the open scenes and of generated objects (hidden, no scene).
        // Assets and preview scenes are not audited.
        private static bool IsAudited(Renderer renderer)
        {
            if (renderer == null || EditorUtility.IsPersistent(renderer))
                return false;
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy ||
                renderer.shadowCastingMode == ShadowCastingMode.Off)
                return false;

            // A mesh renderer without a mesh draws nothing.
            if (renderer is MeshRenderer && (!renderer.TryGetComponent(out MeshFilter filter) || filter.sharedMesh == null))
                return false;

            UnityEngine.SceneManagement.Scene scene = renderer.gameObject.scene;
            if (scene.IsValid())
                return !EditorSceneManager.IsPreviewScene(scene);

            return (renderer.gameObject.hideFlags & HideFlags.DontSave) != 0;
        }

        private static LoogaShadowCasterClass Classify(Renderer renderer, LoogaShadowRendererSource source)
        {
            var meshRenderer = renderer as MeshRenderer;
            bool tracked = meshRenderer != null && source != null && source.IsTracked(meshRenderer);
            if (tracked && source.IsMoving(meshRenderer))
                return LoogaShadowCasterClass.Moving;
            if (renderer.forceRenderingOff)
                return LoogaShadowCasterClass.DrawnElsewhere;
            if (renderer.staticShadowCaster || renderer.isPartOfStaticBatch)
                return tracked ? LoogaShadowCasterClass.TrackedStatic : LoogaShadowCasterClass.Static;
            if (renderer is SkinnedMeshRenderer || renderer is ParticleSystemRenderer || renderer is TrailRenderer ||
                renderer is LineRenderer || renderer is BillboardRenderer)
                return LoogaShadowCasterClass.Animated;
            if (ShadowMotionOverride.Get(renderer) == InstanceShadowMotion.Animated)
                return LoogaShadowCasterClass.Animated;
            if (Deforms(renderer))
                return LoogaShadowCasterClass.Wind;
            if (meshRenderer != null && renderer.gameObject.scene.IsValid() && !Application.isPlaying && source == null)
                return LoogaShadowCasterClass.UntrackedEditMode;

            return LoogaShadowCasterClass.NoReason;
        }

        private static bool Deforms(Renderer renderer)
        {
            renderer.GetSharedMaterials(s_Materials);
            bool deforms = s_Materials.Any(InstanceShaderInspection.CanDeform);
            s_Materials.Clear();
            return deforms;
        }

        // Looga Instancing prototypes: static (automatic or explicit), wind (deforming; cached only in far levels),
        // moving (automatic classification sees motion), no reason (automatic classification off and not static).
        private static void AuditPrototypes(LoogaShadowCasterAuditResult result, List<string> offenders)
        {
            foreach (InstanceRenderer renderer in InstanceOcclusion.Renderers)
            {
                if (renderer == null)
                    continue;

                for (int prototype = 0; prototype < renderer.RegisteredPrototypeCount; prototype++)
                {
                    if (renderer.GetQuality(prototype).ShadowMode == InstanceShadowMode.Off ||
                        renderer.GetResidentCount(prototype) == 0)
                        continue;

                    AddCompatibilityPrototype(result, renderer, prototype);

                    InstanceShadowMotion motion = renderer.GetQuality(prototype).ShadowMotion;
                    if (motion == InstanceShadowMotion.Animated)
                        result.AnimatedPrototypes++;
                    else if (motion == InstanceShadowMotion.Static && renderer.IsStaticShadowCaster(prototype))
                        result.StaticPrototypes++;
                    else if (renderer.PrototypeDeforms(prototype) || motion == InstanceShadowMotion.FreezeBeyond)
                        result.WindPrototypes++;
                    else if (renderer.IsStaticShadowCaster(prototype))
                        result.StaticPrototypes++;
                    else if (renderer.AutomaticStaticShadowCasters)
                        result.MovingPrototypes++;
                    else
                    {
                        result.NoReasonPrototypes++;
                        offenders.Add("Looga Instancing prototype " + renderer.GetPrototypeId(prototype) + " (" +
                            renderer.GetResidentCount(prototype) + " instances, not static, automatic off)");
                    }
                }
            }
        }

        // The material slots of a renderer whose shader casts shadows without a LoogaShadowPages pass.
        private static void AddCompatibilityRenderer(LoogaShadowCasterAuditResult result, Renderer renderer)
        {
            renderer.GetSharedMaterials(s_Materials);
            Mesh mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh :
                renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
            for (int slot = 0; slot < s_Materials.Count; slot++)
            {
                Material material = s_Materials[slot];
                if (!IsCompatibilityCaster(material))
                    continue;

                LoogaShadowCompatibilityCasters casters = GetCompatibility(result, material);
                casters.Renderers++;
                if (mesh != null && slot < mesh.subMeshCount)
                    casters.Triangles += mesh.GetIndexCount(slot) / 3;
            }

            s_Materials.Clear();
        }

        private static void AddCompatibilityPrototype(LoogaShadowCasterAuditResult result, InstanceRenderer renderer,
            int prototype)
        {
            s_Parts.Clear();
            renderer.GetPartsWithoutShadowPages(prototype, s_Parts);
            int instances = renderer.GetResidentCount(prototype);
            foreach ((Material material, int triangles) in s_Parts)
            {
                if (material == null)
                    continue;

                LoogaShadowCompatibilityCasters casters = GetCompatibility(result, material);
                casters.Instances += instances;
                casters.Triangles += (long)instances * triangles;
            }

            s_Parts.Clear();
        }

        private static bool IsCompatibilityCaster(Material material)
        {
            if (material == null)
                return false;

            InstanceShaderCapabilities capabilities = InstanceShaderInspection.Inspect(material);
            return (capabilities & InstanceShaderCapabilities.Shadow) != 0 &&
                (capabilities & InstanceShaderCapabilities.ShadowPages) == 0;
        }

        private static LoogaShadowCompatibilityCasters GetCompatibility(LoogaShadowCasterAuditResult result,
            Material material)
        {
            string shader = material.shader != null ? material.shader.name : "(no shader)";
            if (!result.CompatibilityCasters.TryGetValue(shader, out LoogaShadowCompatibilityCasters casters))
            {
                casters = new LoogaShadowCompatibilityCasters();
                result.CompatibilityCasters.Add(shader, casters);
            }

            return casters;
        }

        private static string Describe(LoogaShadowCasterAuditResult result, bool tracking)
        {
            var report = new StringBuilder();
            report.Append("Looga Shadows caster audit: ").Append(result.Passed ? "PASSED" : "FAILED").Append(", offenders ")
                .Append(result.OffenderCount).Append(Application.isPlaying ? " (Play mode" : " (Edit mode")
                .Append(tracking ? ", automatic tracking active)" : ", automatic tracking not active)").AppendLine();
            report.Append("Renderers:");
            foreach (LoogaShadowCasterClass casterClass in System.Enum.GetValues(typeof(LoogaShadowCasterClass)))
            {
                report.Append(' ').Append(casterClass).Append(' ').Append(result.Count(casterClass)).Append(',');
            }

            report.Length--;
            report.AppendLine();
            report.Append("Looga Instancing prototypes: static ").Append(result.StaticPrototypes).Append(", wind ")
                .Append(result.WindPrototypes).Append(", animated ").Append(result.AnimatedPrototypes).Append(", moving ").Append(result.MovingPrototypes).Append(", no reason ")
                .Append(result.NoReasonPrototypes).Append(". Native terrains with heightmap shadows: ")
                .Append(result.NativeTerrains).AppendLine();
            foreach (string offender in result.Offenders.Take(ListedOffenders))
            {
                report.Append("  offender: ").AppendLine(offender);
            }

            if (result.Offenders.Count > ListedOffenders)
                report.Append("  ... and ").Append(result.Offenders.Count - ListedOffenders).AppendLine(" more");
            report.Append("Compatibility path (shadow casters without a LoogaShadowPages pass): ")
                .Append(result.CompatibilityCasters.Count).AppendLine(" shaders");
            foreach (KeyValuePair<string, LoogaShadowCompatibilityCasters> item in
                result.CompatibilityCasters.OrderByDescending(entry => entry.Value.Triangles))
            {
                report.Append("  ").Append(item.Key).Append(": renderers ").Append(item.Value.Renderers)
                    .Append(", instances ").Append(item.Value.Instances).Append(", triangles ")
                    .Append(item.Value.Triangles).AppendLine();
            }

            return report.ToString();
        }

        private static string PathOf(Transform transform)
        {
            var parts = new List<string>();
            for (Transform current = transform; current != null; current = current.parent)
            {
                parts.Add(current.name);
            }

            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}
