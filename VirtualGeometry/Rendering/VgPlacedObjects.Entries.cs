using System;
using System.Collections.Generic;
using LoogaSoft.Instancing;
using LoogaSoft.Shadows;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LoogaSoft.VirtualGeometry
{
    public static partial class VgPlacedObjects
    {
        private const int ScanBatchSize = 64;
        private const float PartMoveTolerance = 0.0001f;
        // A layer starts again when it holds this many prototypes without instances, for example after many edits.
        private const int MaximumEmptyPrototypes = 64;

        // One placed object: a renderer, or an LOD group with the renderers of all its levels.
        private sealed class Entry
        {
            public GameObject Root;
            public LODGroup Group;
            public Part[] Parts;
            public int LayerIndex;
            public int Prototype;
            public InstanceHandle Handle;
            public Matrix4x4 Matrix;
            public int Index;
            // False while the object moves and draws normally.
            public bool Joined;
            public int Moves;
            public double LastMove = double.NegativeInfinity;
        }

        // The state of a source renderer when its object joined.
        private struct Part
        {
            public MeshRenderer Renderer;
            public MeshFilter Filter;
            public Mesh Mesh;
            public Material[] Materials;
            public bool Masked;
            public ShadowCastingMode Shadows;
            public bool ReceiveShadows;
            public uint RenderingLayers;
            public Matrix4x4 Local;
        }

        #region Join
        private static void Join(MeshRenderer renderer)
        {
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy)
            {
                s_Normal[renderer] = "The renderer is off.";
                if (s_OffSet.Add(renderer)) s_Off.Add(renderer);
                return;
            }
            LODGroup group = GroupOf(renderer);
            if (!group)
            {
                JoinSingle(renderer);
                return;
            }
            // A new part of a group that already joined, for example a renderer that is on again: the group starts again.
            foreach (LOD level in group.GetLODs())
            {
                foreach (Renderer other in level.renderers)
                {
                    if (other is MeshRenderer owned && s_Owners.TryGetValue(owned, out Entry entry)) Leave(entry);
                }
            }
            var parts = new List<Part>();
            string issue = GroupIssue(group, parts, out bool waits);
            if (issue == null)
            {
                InstancePrototypeCompilation compilation = InstancePrototypeCompiler.Compile(group.gameObject);
                issue = Issue(compilation) ?? TryAdd(group.gameObject, group, parts.ToArray(), compilation.Prototype);
            }
            if (issue == null) return;

            foreach (Part part in parts) StayNormal(part.Renderer, issue, waits);
            StayNormal(renderer, issue, waits);
        }

        private static void JoinSingle(MeshRenderer renderer)
        {
            string issue = RendererIssue(renderer, out Part part, true, out bool waits);
            if (issue == null)
            {
                issue = GetTemplate(renderer, part, out InstancePrototype prototype) ??
                    TryAdd(renderer.gameObject, null, new[] { part }, prototype);
            }
            if (issue != null) StayNormal(renderer, issue, waits);
        }

        private static void StayNormal(MeshRenderer renderer, string issue, bool waits)
        {
            s_Normal[renderer] = issue;
            if (waits) s_WaitForData.Add(renderer);
            // The check took the renderer from the shadow tracking.
            if (!renderer.forceRenderingOff) LoogaShadowCasterTracking.Source?.Track(renderer);
        }

        private static string Issue(InstancePrototypeCompilation compilation)
        {
            if (!compilation.Succeeded) return compilation.Summary;
            return compilation.Prototype.UsesVirtualGeometry ? null : compilation.Prototype.VirtualGeometryIssue ??
                "The object cannot draw as virtual geometry.";
        }

        private static string TryAdd(GameObject root, LODGroup group, Part[] parts, InstancePrototype prototype)
        {
            var entry = new Entry
            {
                Root = root,
                Group = group,
                Parts = parts,
                LayerIndex = root.layer,
                Matrix = root.transform.localToWorldMatrix
            };
            try
            {
                Layer layer = s_Layers[entry.LayerIndex] ??= new Layer(entry.LayerIndex);
                layer.Add(entry, prototype);
            }
            catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException ||
                exception is InvalidOperationException)
            {
                return exception.Message;
            }
            entry.Joined = true;
            entry.Index = s_Entries.Count;
            s_Entries.Add(entry);
            foreach (Part part in parts) s_Owners[part.Renderer] = entry;
            SetSourcesOff(entry, true);
            s_ScanChanged = true;
            return null;
        }

        // Back to normal rendering, but still tracked.
        private static void Hide(Entry entry)
        {
            if (!entry.Joined) return;

            entry.Joined = false;
            s_Layers[entry.LayerIndex]?.Remove(entry);
            SetSourcesOff(entry, false);
            foreach (Part part in entry.Parts)
            {
                // Automatic caster tracking in Play mode takes new renderers only on a scene load.
                if (part.Renderer) LoogaShadowCasterTracking.Source?.Track(part.Renderer);
            }
        }

        private static void Leave(Entry entry)
        {
            Hide(entry);
            s_Moving.Remove(entry);
            foreach (Part part in entry.Parts)
            {
                if (!ReferenceEquals(part.Renderer, null)) s_Owners.Remove(part.Renderer);
            }
            int last = s_Entries.Count - 1;
            s_Entries[entry.Index] = s_Entries[last];
            s_Entries[entry.Index].Index = entry.Index;
            s_Entries.RemoveAt(last);
            s_ScanChanged = true;
        }

        private static void Reject(Entry entry, string issue)
        {
            Leave(entry);
            foreach (Part part in entry.Parts)
            {
                if (part.Renderer) s_Normal[part.Renderer] = issue;
            }
        }

        private static void SetSourcesOff(Entry entry, bool off)
        {
            foreach (Part part in entry.Parts)
            {
                if (part.Renderer) part.Renderer.forceRenderingOff = off;
            }
        }
        #endregion

        #region Checks
        // The LOD group that shows the renderer, or null.
        private static LODGroup GroupOf(MeshRenderer renderer)
        {
            LODGroup group = renderer.GetComponentInParent<LODGroup>(true);
            if (!group || !group.enabled) return null;

            foreach (LOD level in group.GetLODs())
            {
                if (Array.IndexOf(level.renderers, renderer) >= 0) return group;
            }
            return null;
        }

        // Virtual geometry draws the first level only and selects its own detail, so only that level needs the data. The
        // other levels must be free of values that Looga Instancing cannot draw.
        private static string GroupIssue(LODGroup group, List<Part> parts, out bool waits)
        {
            waits = false;
            LOD[] levels = group.GetLODs();
            string issue = null;
            var seen = new HashSet<Renderer>();
            for (int level = 0; level < levels.Length; level++)
            {
                foreach (Renderer source in levels[level].renderers)
                {
                    if (!source || !source.enabled || !source.gameObject.activeInHierarchy || !seen.Add(source)) continue;
                    if (source is not MeshRenderer renderer)
                    {
                        issue ??= $"The LOD group has a {source.GetType().Name}.";
                        continue;
                    }
                    string partIssue = RendererIssue(renderer, out Part part, level == 0, out bool partWaits);
                    waits |= partWaits;
                    part.Renderer = renderer;
                    part.Local = group.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                    parts.Add(part);
                    if (renderer.gameObject.layer != group.gameObject.layer)
                    {
                        partIssue ??= "The parts of the LOD group are on different layers.";
                    }
                    issue ??= partIssue;
                }
            }
            return issue ?? (parts.Count == 0 ? "The LOD group shows no mesh." : null);
        }

        private static string RendererIssue(MeshRenderer renderer, out Part part, bool needsData, out bool waits)
        {
            waits = false;
            part = default;
            GameObject source = renderer.gameObject;
            if (!renderer.enabled || !source.activeInHierarchy) return "The renderer is off.";
            if (renderer.forceRenderingOff) return "Another system draws the object.";
            if ((source.hideFlags & HideFlags.DontSave) != 0 || !source.scene.IsValid() || IsInPreview(source))
            {
                return "The object is not a saved object of a scene.";
            }
            // Looga Shadows can hold the shadow mode of the renderer: this gives the value of the scene back.
            LoogaShadowCasterTracking.Source?.Untrack(renderer);
            string issue = SettingsIssue(renderer, source);
            if (issue == null)
            {
                part = new Part
                {
                    Renderer = renderer,
                    Filter = renderer.GetComponent<MeshFilter>(),
                    Materials = renderer.sharedMaterials,
                    Shadows = renderer.shadowCastingMode,
                    ReceiveShadows = renderer.receiveShadows,
                    RenderingLayers = renderer.renderingLayerMask,
                    Local = Matrix4x4.identity
                };
                part.Mesh = part.Filter ? part.Filter.sharedMesh : null;
                part.Masked = VgMaterials.AnyMasked(part.Materials);
                issue = MeshIssue(part, needsData, out waits);
            }
            return issue;
        }

        private static string SettingsIssue(MeshRenderer renderer, GameObject source)
        {
            if (renderer.isPartOfStaticBatch) return "Static batching merged the mesh.";
            if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return "The renderer draws only shadows.";
            if (renderer.HasPropertyBlock()) return "A script gives the renderer its own material values (property block).";
            if (renderer.additionalVertexStreams) return "The renderer has additional vertex streams.";
            if (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 65534) return "The renderer has a baked lightmap.";

            var settings = source.GetComponentInParent<InstanceVirtualGeometry>(true);
            return settings && settings.enabled && settings.Mode == InstanceVirtualGeometryMode.Off
                ? $"The Instance Virtual Geometry component of '{settings.name}' turns virtual geometry off."
                : null;
        }

        private static string MeshIssue(in Part part, bool needsData, out bool waits)
        {
            waits = false;
            if (!part.Mesh) return "There is no mesh.";
            if (part.Materials.Length != part.Mesh.subMeshCount) return "The renderer needs one material for each sub-mesh.";
            if (!needsData) return null;

            foreach (Material material in part.Materials)
            {
                string issue = VgMaterials.Issue(material);
                if (issue != null) return issue;
            }
#if UNITY_EDITOR
            // A script can change such a mesh in place. A player has no data for it either.
            if (!UnityEditor.EditorUtility.IsPersistent(part.Mesh)) return "The mesh is not a saved asset.";
#endif
            return VgMeshes.TryGetOrQueue(part.Mesh, part.Materials, out string reason, out waits) ? null : reason;
        }

        private static bool IsInPreview(GameObject source)
        {
#if UNITY_EDITOR
            return UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(source.scene);
#else
            return false;
#endif
        }

        private static bool HasChanged(Entry entry, bool full)
        {
            if (!entry.Root) return true;

            foreach (Part part in entry.Parts)
            {
                MeshRenderer renderer = part.Renderer;
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) return true;
                if (!full) continue;

                if (renderer.gameObject.layer != entry.LayerIndex || !part.Filter || part.Filter.sharedMesh != part.Mesh ||
                    renderer.HasPropertyBlock() || renderer.receiveShadows != part.ReceiveShadows ||
                    renderer.renderingLayerMask != part.RenderingLayers ||
                    entry.Joined && renderer.shadowCastingMode != part.Shadows) return true;

                renderer.GetSharedMaterials(s_Materials);
                bool same = s_Materials.Count == part.Materials.Length;
                for (int index = 0; same && index < part.Materials.Length; index++)
                {
                    same = s_Materials[index] == part.Materials[index] && s_Materials[index];
                }
                s_Materials.Clear();
                if (!same) return true;

                if (entry.Group && HasMoved(part.Local,
                    entry.Root.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix)) return true;
            }
            return false;
        }

        private static bool HasMoved(in Matrix4x4 from, in Matrix4x4 to)
        {
            for (int element = 0; element < 16; element++)
            {
                if (Mathf.Abs(from[element] - to[element]) > PartMoveTolerance) return true;
            }
            return false;
        }
        #endregion

        #region Templates
        // Single renderers with equal content share one prototype. A hidden object with only the renderer gives it, because
        // the compiler reads all renderers below an object.
        private sealed class Template
        {
            public GameObject Object;
            public Mesh Mesh;
            public Material[] Materials;
            public ShadowCastingMode Shadows;
            public bool ReceiveShadows;
            public uint RenderingLayers;
            public float MeshLodBias;
            public int ForcedMeshLod;
            public VgMeshAsset BakedMesh;
            public bool AlongLight;
            public InstancePrototype Prototype;
            public string Issue;
        }

        private static readonly Dictionary<int, List<Template>> s_Templates = new();

        private static string GetTemplate(MeshRenderer renderer, in Part part, out InstancePrototype prototype)
        {
            renderer.TryGetComponent(out InstanceVirtualGeometry settings);
            if (settings && !settings.enabled) settings = null;
            var wanted = new Template
            {
                Mesh = part.Mesh,
                Materials = part.Materials,
                Shadows = part.Shadows,
                ReceiveShadows = part.ReceiveShadows,
                RenderingLayers = part.RenderingLayers,
                MeshLodBias = renderer.meshLodSelectionBias,
                ForcedMeshLod = renderer.forceMeshLod,
                BakedMesh = settings ? settings.Mesh : null,
                AlongLight = settings && settings.ShadowBiasAlongLight
            };
            int key = HashCode.Combine(part.Mesh, part.Materials[0], part.Materials.Length, part.Shadows);
            if (!s_Templates.TryGetValue(key, out List<Template> templates))
            {
                s_Templates.Add(key, templates = new List<Template>());
            }
            Template template = templates.Find(other => IsSame(other, wanted));
            if (template == null)
            {
                template = wanted;
                Compile(template);
                templates.Add(template);
            }
            prototype = template.Prototype;
            return template.Issue;
        }

        private static bool IsSame(Template a, Template b)
        {
            if (a.Mesh != b.Mesh || a.Materials.Length != b.Materials.Length || a.Shadows != b.Shadows ||
                a.ReceiveShadows != b.ReceiveShadows || a.RenderingLayers != b.RenderingLayers ||
                a.MeshLodBias != b.MeshLodBias || a.ForcedMeshLod != b.ForcedMeshLod || a.BakedMesh != b.BakedMesh ||
                a.AlongLight != b.AlongLight) return false;

            for (int index = 0; index < a.Materials.Length; index++)
            {
                if (a.Materials[index] != b.Materials[index]) return false;
            }
            return true;
        }

        private static void Compile(Template template)
        {
            var source = new GameObject(template.Mesh.name) { hideFlags = HideFlags.HideAndDontSave };
            source.SetActive(false);
            source.AddComponent<MeshFilter>().sharedMesh = template.Mesh;
            var renderer = source.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = template.Materials;
            renderer.shadowCastingMode = template.Shadows;
            renderer.receiveShadows = template.ReceiveShadows;
            renderer.renderingLayerMask = template.RenderingLayers;
            renderer.meshLodSelectionBias = template.MeshLodBias;
            renderer.forceMeshLod = (short)template.ForcedMeshLod;
            if (template.BakedMesh || template.AlongLight)
            {
                var settings = source.AddComponent<InstanceVirtualGeometry>();
                settings.Mesh = template.BakedMesh;
                settings.ShadowBiasAlongLight = template.AlongLight;
            }
            template.Object = source;
            InstancePrototypeCompilation compilation = InstancePrototypeCompiler.Compile(source);
            template.Issue = Issue(compilation);
            template.Prototype = template.Issue == null ? compilation.Prototype : null;
        }

        private static void ForgetTemplates(ICollection<EntityId> ids)
        {
            foreach (List<Template> templates in s_Templates.Values)
            {
                for (int index = templates.Count - 1; index >= 0; index--)
                {
                    Template template = templates[index];
                    if (template.Mesh && !ids.Contains(template.Mesh.GetEntityId()) && !Uses(template.Materials, ids)) continue;

                    Object.DestroyImmediate(template.Object);
                    templates.RemoveAt(index);
                }
            }
        }

        private static void ReleaseTemplates()
        {
            foreach (List<Template> templates in s_Templates.Values)
            {
                foreach (Template template in templates) Object.DestroyImmediate(template.Object);
            }
            s_Templates.Clear();
        }
        #endregion

        #region Layers
        // One instance renderer for each GameObject layer.
        private sealed class Layer : IDisposable
        {
            private readonly int _layer;
            private readonly List<int> _counts = new();
            private InstanceRenderer _renderer;
            private bool _changed;

            /// <summary>Many prototypes have no instance.</summary>
            public bool WantsReset { get; private set; }

            public Layer(int layer)
            {
                _layer = layer;
                _renderer = Create();
            }

            private InstanceRenderer Create()
            {
                return new InstanceRenderer(layer: _layer, worldSourceId: "placed-objects:layer:" + _layer,
                    worldContentKind: InstanceWorldContentKind.SceneObject)
                {
                    // A normal renderer has no distance limit.
                    MaxDistance = float.PositiveInfinity
                };
            }

            public void Add(Entry entry, InstancePrototype prototype)
            {
                entry.Prototype = _renderer.Register(prototype);
                entry.Handle = _renderer.Add(entry.Prototype, entry.Matrix);
                while (_counts.Count <= entry.Prototype) _counts.Add(0);
                _counts[entry.Prototype]++;
                _changed = true;
            }

            public void Move(Entry entry, Matrix4x4 matrix)
            {
                _renderer.Update(entry.Handle, matrix);
                _changed = true;
            }

            public void Remove(Entry entry)
            {
                _renderer.Remove(entry.Handle);
                _counts[entry.Prototype]--;
                _changed = true;
            }

            public void Flush()
            {
                if (!_changed) return;

                _changed = false;
                int empty = 0;
                foreach (int count in _counts)
                {
                    if (count == 0) empty++;
                }
                WantsReset = empty > MaximumEmptyPrototypes && empty > _counts.Count / 2;
                _renderer.Flush();
            }

            public void Reset()
            {
                _renderer.Dispose();
                _renderer = Create();
                _counts.Clear();
                WantsReset = false;
            }

            public void Dispose()
            {
                _renderer.Dispose();
            }
        }
        #endregion

        #region Transform scan
        private static TransformAccessArray s_Transforms;
        private static NativeArray<float4x4> s_Matrices;
        private static NativeArray<bool> s_Moved;
        private static bool s_ScanChanged;
        private static readonly List<(Entry Entry, Matrix4x4 Matrix)> s_MovedEntries = new();

        private static void ScanTransforms(double now)
        {
            if (s_ScanChanged) RebuildScan();
            if (!s_Transforms.isCreated || s_Transforms.length == 0) return;

            new ScanJob { Matrices = s_Matrices, Moved = s_Moved }.ScheduleReadOnly(s_Transforms, ScanBatchSize).Complete();
            for (int index = 0; index < s_Transforms.length; index++)
            {
                if (s_Moved[index]) s_MovedEntries.Add((s_Entries[index], s_Matrices[index]));
            }
            // A move can remove an entry, which changes the order of the list.
            foreach ((Entry entry, Matrix4x4 matrix) in s_MovedEntries) OnMoved(entry, matrix, now);
            s_MovedEntries.Clear();
        }

        // The scan has the order of the entries.
        private static void RebuildScan()
        {
            DisposeScan();
            if (s_Entries.Count == 0) return;

            int capacity = s_Entries.Count;
            s_Transforms = new TransformAccessArray(capacity);
            s_Matrices = new NativeArray<float4x4>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            s_Moved = new NativeArray<bool>(capacity, Allocator.Persistent);
            for (int index = 0; index < capacity; index++)
            {
                Entry entry = s_Entries[index];
                s_Transforms.Add(entry.Root ? entry.Root.transform : null);
                s_Matrices[index] = entry.Matrix;
            }
        }

        private static void DisposeScan()
        {
            s_ScanChanged = false;
            if (!s_Transforms.isCreated) return;

            s_Transforms.Dispose();
            s_Matrices.Dispose();
            s_Moved.Dispose();
        }

        [BurstCompile]
        private struct ScanJob : IJobParallelForTransform
        {
            public NativeArray<float4x4> Matrices;
            [WriteOnly] public NativeArray<bool> Moved;

            public void Execute(int index, TransformAccess transform)
            {
                if (!transform.isValid)
                {
                    Moved[index] = false;
                    return;
                }
                float4x4 matrix = transform.localToWorldMatrix;
                bool moved = !matrix.Equals(Matrices[index]);
                Moved[index] = moved;
                if (moved) Matrices[index] = matrix;
            }
        }
        #endregion
    }
}
