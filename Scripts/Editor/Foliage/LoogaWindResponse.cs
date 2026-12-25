using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoogaSoft.Lighting.Editor
{
    /// <summary>
    /// Limits the wind skeleton motion of plants to their size, so all plants show one wind level without a setting for
    /// each plant. The strength of the world wind stays one value: the strength of the VegetationWindField.
    /// </summary>
    /// <remarks>
    /// Real plants follow three simple rules. A tall plant sways farther than a small plant, but less for its height, and a
    /// tall plant sways slower. Here the sway grows with the square root of the height, and the speed falls with it. A long
    /// branch is stiff: the tip of each part moves at a limited speed against its parent, so the long branches of a tree do
    /// not swing on their own. The constants come from the approved motion of the Kubera World plants from 0.5 m ferns to
    /// 116 m trees. The rule only reduces motion, so a plant that is stiffer by design stays stiff.
    /// </remarks>
    public static class LoogaWindResponse
    {
        // The largest sway of a plant that is 1 m high, in meters, at the full strength of the wind field. The sway is the
        // range that 90 % of the element tips stay in.
        private const float SwayPerRootMeter = 0.162f;
        // The largest wind speed (_WindParams.y) of a plant that is 1 m high. Its sway takes half the time of a plant that
        // is 4 m high.
        private const float SpeedPerRootMeter = 4.3f;
        // The largest speed in meters per second of the tip of a branch against its parent: the angle of a level x its median
        // length x its frequency x the wind speed.
        private const float MaximumBranchSpeed = 0.25f;
        // The steady share of the wind (VegetationWindField lean) that the constants were measured with.
        private const float Lean = 0.3f;
        private const float TipShare = 0.9f;
        private const float TimeStep = 0.1f;
        private const int TimeSteps = 200;
        // A change smaller than this does not write the material again.
        private const float Tolerance = 0.02f;
        // The sway is not quite proportional to the angles, so the share is measured again.
        private const int Passes = 4;
        // Enough tips for a stable share. A large skeleton uses an even selection.
        private const int MaximumTips = 600;

        private static readonly int SkeletonId = Shader.PropertyToID("_WindSkeleton");
        private static readonly int GridId = Shader.PropertyToID("_WindSkeletonGrid");
        private static readonly int AngleId = Shader.PropertyToID("_WindSkeletonAngle");
        private static readonly int FrequencyId = Shader.PropertyToID("_WindSkeletonFrequency");
        private static readonly int ParamsId = Shader.PropertyToID("_WindSkeletonParams");
        private static readonly int WindId = Shader.PropertyToID("_WindParams");

        /// <summary>The largest sway in meters of a plant of this height in meters.</summary>
        public static float MaximumSway(float height) => SwayPerRootMeter * Mathf.Sqrt(Mathf.Max(height, 0.01f));

        /// <summary>The largest wind speed (_WindParams.y) of a plant of this height in meters.</summary>
        public static float MaximumSpeed(float height) => SpeedPerRootMeter / Mathf.Sqrt(Mathf.Max(height, 0.01f));

        /// <summary>
        /// Limits the skeleton angles and the wind speed of the materials. The materials of one skeleton (bark and leaves
        /// of a tree) change together, so the parts stay attached. Materials without a wind skeleton do not change.
        /// Returns a report with one line for each changed skeleton.
        /// </summary>
        public static string LimitToSize(IEnumerable<Material> materials)
        {
            var report = new StringBuilder();
            IEnumerable<IGrouping<Texture, Material>> groups = materials
                .Where(material => material && material.IsKeywordEnabled("_LOOGA_WIND_SKELETON") && material.GetTexture(SkeletonId))
                .Distinct().GroupBy(material => material.GetTexture(SkeletonId));
            foreach (IGrouping<Texture, Material> group in groups)
            {
                Vector4[] skeleton = Read(group.Key);
                int width = group.Key.width;
                Material first = group.First();
                int count = Mathf.Min((int)first.GetVector(GridId).z, width);
                // A leaf and a bark material of one tree can have different angles of a level that only one of them uses.
                Vector4 angles = group.Select(material => material.GetVector(AngleId)).Aggregate(Vector4.Max);
                float height = Height(skeleton, width, count);
                if (height <= 0f) continue;

                float sway = Sway(skeleton, width, count, angles, first.GetVector(FrequencyId), first.GetVector(ParamsId));
                float share = 1f;
                float limited = sway;
                for (int pass = 0; pass < Passes && limited > MaximumSway(height) * (1f + 0.25f * Tolerance); pass++)
                {
                    share *= MaximumSway(height) / limited;
                    limited = Sway(skeleton, width, count, angles * share, first.GetVector(FrequencyId), first.GetVector(ParamsId));
                }
                float speed = Mathf.Min(group.Min(material => material.GetVector(WindId).y), MaximumSpeed(height));
                float oldSpeed = group.Max(material => material.GetVector(WindId).y);
                Vector4 branch = BranchAngles(skeleton, width, count, first.GetVector(FrequencyId) * speed);
                if (share > 1f - Tolerance) share = 1f;
                bool limitAngle = share < 1f || Exceeds(angles, branch);
                bool limitSpeed = speed < oldSpeed * (1f - Tolerance);
                if (!limitAngle && !limitSpeed) continue;

                if (limitAngle)
                {
                    limited = Sway(skeleton, width, count, Vector4.Min(angles * share, branch), first.GetVector(FrequencyId),
                        first.GetVector(ParamsId));
                }

                foreach (Material material in group)
                {
                    if (limitAngle)
                    {
                        Vector4 old = material.GetVector(AngleId);
                        Vector4 angle = Vector4.Min(old * share, branch);
                        material.SetVector(AngleId, angle);
                        // The reach is in proportion to the sum of the angles.
                        Vector4 grid = material.GetVector(GridId);
                        grid.w *= Sum(angle) / Mathf.Max(Sum(old), 1e-6f);
                        material.SetVector(GridId, grid);
                    }
                    if (limitSpeed)
                    {
                        Vector4 wind = material.GetVector(WindId);
                        wind.y = speed;
                        material.SetVector(WindId, wind);
                    }
                    EditorUtility.SetDirty(material);
                }
                report.AppendFormat(CultureInfo.InvariantCulture, "{0} ({1} materials), {2:F1} m high: sway {3:F2} -> {4:F2} m, " +
                    "speed {5:F2} -> {6:F2}\n", first.name, group.Count(), height, sway, limitAngle ? limited : sway, oldSpeed, speed);
            }
            return report.ToString();
        }

        private static float Sum(Vector4 value) => value.x + value.y + value.z + value.w;

        private static bool Exceeds(Vector4 angles, Vector4 limit)
        {
            for (int level = 0; level <= LoogaWindSkeletonBaker.MaxLevel; level++)
            {
                if (angles[level] > limit[level] * (1f + Tolerance)) return true;
            }
            return false;
        }

        // The largest angle of each level for MaximumBranchSpeed. A level without elements has no limit.
        private static Vector4 BranchAngles(Vector4[] skeleton, int width, int count, Vector4 rate)
        {
            var lengths = new List<float>[LoogaWindSkeletonBaker.MaxLevel + 1];
            for (int level = 0; level < lengths.Length; level++) lengths[level] = new List<float>();
            for (int element = 0; element < count; element++)
            {
                if (IsStatic(skeleton, width, element)) continue;

                int level = Mathf.Clamp((int)skeleton[2 * width + element].x, 0, LoogaWindSkeletonBaker.MaxLevel);
                lengths[level].Add(skeleton[width + element].w);
            }
            Vector4 angles = Vector4.positiveInfinity;
            for (int level = 0; level < lengths.Length; level++)
            {
                if (lengths[level].Count == 0) continue;

                lengths[level].Sort();
                float length = lengths[level][lengths[level].Count / 2];
                angles[level] = MaximumBranchSpeed / Mathf.Max(length * rate[level], 1e-4f);
            }
            return angles;
        }

        // The skeleton texture can be an import without CPU data, so it is read through the GPU.
        private static Vector4[] Read(Texture texture)
        {
            RenderTexture target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGBFloat,
                RenderTextureReadWrite.Linear);
            try
            {
                Graphics.CopyTexture(texture, 0, 0, target, 0, 0);
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(target, 0);
                request.WaitForCompletion();
                return request.GetData<Vector4>().ToArray();
            }
            finally
            {
                RenderTexture.ReleaseTemporary(target);
            }
        }

        private static bool IsStatic(Vector4[] skeleton, int width, int element) =>
            ((Vector3)skeleton[width + element]).sqrMagnitude < 0.25f;

        private static Vector3 Tip(Vector4[] skeleton, int width, int element) =>
            (Vector3)skeleton[element] + (Vector3)skeleton[width + element] * skeleton[width + element].w;

        // The height above the origin. A plant that hangs from its origin has no part above it: its length counts.
        private static float Height(Vector4[] skeleton, int width, int count)
        {
            float height = 0f;
            float depth = 0f;
            for (int element = 0; element < count; element++)
            {
                if (IsStatic(skeleton, width, element)) continue;

                float tip = Tip(skeleton, width, element).y;
                height = Mathf.Max(height, tip);
                depth = Mathf.Max(depth, -tip);
            }
            return height > 0f ? height : depth;
        }

        // The range of motion that most element tips stay in, in meters.
        private static float Sway(Vector4[] skeleton, int width, int count, Vector4 angles, Vector4 frequency, Vector4 bend)
        {
            int[] elements = Enumerable.Range(0, count).Where(element => !IsStatic(skeleton, width, element)).ToArray();
            int step = Mathf.Max(1, Mathf.CeilToInt(elements.Length / (float)MaximumTips));
            var ranges = new List<float>();
            for (int index = 0; index < elements.Length; index += step)
            {
                Vector3 low = Vector3.positiveInfinity;
                Vector3 high = Vector3.negativeInfinity;
                for (int time = 0; time < TimeSteps; time++)
                {
                    Vector3 position = MovedTip(skeleton, width, elements[index], time * TimeStep, angles, frequency, bend);
                    low = Vector3.Min(low, position);
                    high = Vector3.Max(high, position);
                }
                ranges.Add((high - low).magnitude);
            }
            ranges.Sort();
            return ranges.Count == 0 ? 0f : ranges[Mathf.Min((int)(ranges.Count * TipShare), ranges.Count - 1)];
        }

        // The element tip at a time. The same motion as VegetationSkeletonBendAtTime (VegetationDeformation.hlsl), with the
        // wind along X at full strength.
        private static Vector3 MovedTip(Vector4[] skeleton, int width, int element, float time, Vector4 angles, Vector4 frequency,
            Vector4 bend)
        {
            Vector3 rest = Tip(skeleton, width, element);
            Vector3 position = rest;
            for (int level = 0; level <= LoogaWindSkeletonBaker.MaxLevel; level++)
            {
                Vector4 pivot = skeleton[element];
                Vector4 axis = skeleton[width + element];
                Vector4 info = skeleton[2 * width + element];
                int depth = Mathf.Clamp((int)info.x, 0, LoogaWindSkeletonBaker.MaxLevel);
                float phase = time * frequency[depth] + info.y * 2f * Mathf.PI;
                float wave = Mathf.Sin(phase) * 0.7f + Mathf.Sin(phase * 1.73f + 1.1f) * 0.3f;
                float push = angles[depth] * (Lean + (1f - Lean) * (0.35f + 0.65f * wave));
                float swing = angles[depth] * bend.y * Mathf.Sin(phase * 1.37f + 2.3f);
                Vector3 offset = position - (Vector3)pivot;
                float along = Mathf.Pow(Mathf.Clamp01(Vector3.Dot(offset, axis) / Mathf.Max(axis.w * bend.x, 0.01f)),
                    Mathf.Max(bend.z, 0.01f));
                int parent = (int)pivot.w;
                if (parent == element)
                {
                    Vector3 moved = offset + (Vector3.right * push + Vector3.forward * swing) *
                        (Mathf.Max(Vector3.Dot(offset, axis), 0f) * along);
                    position = (Vector3)pivot + moved * (offset.magnitude / Mathf.Max(moved.magnitude, 0.0001f));
                    break;
                }
                position = (Vector3)pivot + Quaternion.AngleAxis(swing * along * Mathf.Rad2Deg, TurnAxis(axis, Vector3.forward)) *
                    (Quaternion.AngleAxis(push * along * Mathf.Rad2Deg, TurnAxis(axis, Vector3.right)) * offset);
                element = parent;
            }
            return bend.w > 0f ? Vector3.Lerp(rest, position, Mathf.SmoothStep(0f, 1f, rest.y / bend.w)) : position;
        }

        private static Vector3 TurnAxis(Vector3 axis, Vector3 direction)
        {
            Vector3 turn = Vector3.Cross(axis, direction);
            return turn.magnitude > 0.05f ? turn.normalized : Vector3.Cross(Vector3.up, direction);
        }
    }
}
