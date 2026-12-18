using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    // Estimates before reduction. Regional vertex locks contribute a per-mesh minimum,
    // while whole-mesh Keep rules stay fixed and the remaining budget is shared.
    internal static class DecimateTargetPlanner
    {
        private static readonly HashSet<string> reportedLimits = new HashSet<string>(StringComparer.Ordinal);

        internal sealed class Plan
        {
            internal readonly Dictionary<string, int> targets = new Dictionary<string, int>();
            internal readonly HashSet<string> adjustable = new HashSet<string>();
            internal readonly HashSet<string> protectedIds = new HashSet<string>();
            // Renderers pinned to an explicit MeshOptimizationRule triangle target.
            internal readonly HashSet<string> fixedTargetIds = new HashSet<string>();
            // A selected, unprotected renderer the planner could not put into the adjustable
            // pool (unsupported mesh, or an explicit target that could not be honoured).
            internal readonly Dictionary<string, string> skippedReasons = new Dictionary<string, string>();
            // Renderers pinned by an explicit rule target or a user lock rather than the
            // adjustable pool. Exposed so callers can explain a measured budget overshoot.
            internal readonly HashSet<string> lockedIds = new HashSet<string>();
            internal readonly HashSet<string> unsupportedIds = new HashSet<string>();
            internal long sourceTriangles;
            internal long requestedTriangles;
            internal long minimumTriangles;
            internal long estimatedTriangles;
            internal long fixedTriangles;
            internal long adjustableSourceTriangles;
            internal long adjustableMinimumTriangles;
            internal long protectedTriangles;
            internal long unsupportedTriangles;
            internal long lockedTriangles;
            internal long fixedTargetTriangles;
            internal bool targetUnreachable;
            internal bool fixedTargetsExceedRequested;
        }

        private struct AllocationRow
        {
            internal string id;
            internal int count;
            internal int minimum;
            internal float importance;
        }

        /// <summary>Uses a bounded vertex-normal sample as a relative collapse-error estimate.</summary>
        internal static float EstimateErrorImportance(Mesh mesh)
        {
            if (!mesh || !mesh.isReadable) return 1f;
            Vector3[] normals = mesh.normals;
            if (normals == null || normals.Length != mesh.vertexCount) return 1f;
            if (normals.Length == 0) return 1f;

            int sampleStride = Math.Max(1, (int)Math.Ceiling(normals.Length / 512.0));
            Vector3 normalSum = Vector3.zero;
            int samples = 0;
            for (int i = 0; i < normals.Length; i += sampleStride)
            {
                if (normals[i].sqrMagnitude <= 1e-12f) continue;
                normalSum += normals[i].normalized;
                samples++;
            }
            if (samples == 0) return 1f;
            if (normalSum.sqrMagnitude <= 1e-12f) return 2.5f;

            Vector3 meanNormal = normalSum.normalized;
            double deviation = 0.0;
            for (int i = 0; i < normals.Length; i += sampleStride)
            {
                if (normals[i].sqrMagnitude <= 1e-12f) continue;
                deviation += 1f - Mathf.Clamp(Vector3.Dot(normals[i].normalized, meanNormal), -1f, 1f);
            }
            float curvature = Mathf.Sqrt(Mathf.Clamp01((float)(deviation / samples) * 0.5f));
            return 1f + 1.5f * curvature;
        }

        internal static bool IsLocked(OptimizationConfig options, MeshOptimizationRule rule, string id) =>
            options.decimateLockedRendererIds != null && options.decimateLockedRendererIds.Contains(id) ||
            rule != null && rule.useCustomDecimateRatio &&
            (options.decimateAutoManagedRendererIds == null || !options.decimateAutoManagedRendererIds.Contains(id));

        /// <summary>
        /// Shared plan/execute gate. A skinned mesh with no weighted influences cannot corrupt a
        /// skin palette, so an unused/mismatched bind-pose list must not make it unreducible.
        /// </summary>
        internal static bool SupportedForPlanning(Mesh source, Renderer renderer, out string reason)
        {
            reason = DecimateMeshReducer.UnsupportedReason(source, renderer);
            if (reason == null) return true;
            if (!(renderer is SkinnedMeshRenderer) || !source || !source.isReadable)
                return false;
            if (!HasNoWeightedInfluences(source)) return false;
            for (int submesh = 0; submesh < source.subMeshCount; submesh++)
                if (source.GetTopology(submesh) != MeshTopology.Triangles)
                    return false;
            reason = null;
            return true;
        }

        private static bool HasNoWeightedInfluences(Mesh mesh)
        {
            using (NativeArray<BoneWeight1> weights = mesh.GetAllBoneWeights())
            {
                for (int i = 0; i < weights.Length; i++)
                    if (weights[i].weight > 0f) return false;
            }
            return true;
        }

        internal static Plan Calculate(GameObject avatar, OptimizationConfig options, bool distribute = true,
            ICollection<string> externallyFixedIds = null, bool allowWeightlessSkinPalette = false)
        {
            var plan = new Plan();
            if (!avatar || options == null) return plan;
            HashSet<string> externalFixed = externallyFixedIds == null
                ? null
                : new HashSet<string>(externallyFixedIds, StringComparer.Ordinal);

            var rows = avatar.GetComponentsInChildren<Renderer>(true)
                .Where(r => r.enabled && r.gameObject.activeInHierarchy && CoreAvatarAnalyzer.MeshOf(r))
                .Select(r => new
                {
                    renderer = r,
                    id = HierarchyId.Of(avatar.transform, r.transform),
                    mesh = CoreAvatarAnalyzer.MeshOf(r)
                }).ToArray();

            var free = new List<AllocationRow>();
            long fixedCount = 0;
            long explicitFixedTargets = 0;
            foreach (var row in rows)
            {
                long triangleCount = CoreMeshUtility.CountTriangles(row.mesh);
                int count = (int)Math.Min(int.MaxValue, triangleCount);
                plan.sourceTriangles += triangleCount;

                var rule = options.meshRules?.FirstOrDefault(x => x != null && x.rendererId == row.id);
                bool selected = DecimateMeshReducer.Selected(options, row.id);
                bool externallyFixed = externalFixed != null && externalFixed.Contains(row.id);
                bool protectedMesh = externallyFixed || DecimateMeshReducer.Protected(avatar, row.renderer, rule,
                    options.decimateSelectedOnly && selected, options);
                if (protectedMesh)
                {
                    plan.protectedIds.Add(row.id);
                    plan.protectedTriangles += count;
                }

                string unsupportedReason = DecimateMeshReducer.UnsupportedReason(row.mesh, row.renderer);
                bool supported = unsupportedReason == null ||
                                 allowWeightlessSkinPalette &&
                                 SupportedForPlanning(row.mesh, row.renderer, out unsupportedReason);
                bool eligible = selected && !protectedMesh && supported && count > 1;
                bool[] locks = eligible && !options.decimateUseSoftFaceProtection
                    ? ReductionRegionProtection.BuildVertexLocks(avatar, row.renderer, row.mesh)
                    : null;
                int minimum = eligible
                    ? (int)Math.Min(count, ReductionRegionProtection.MinimumTriangleCount(row.mesh, locks))
                    : count;
                int fixedTarget = count;
                // Triangles this renderer pins back onto the fixed load, shrinking the pool the
                // adjustable renderers share. For non-adjustable rows this equals their plan target.
                long fixedContribution = count;

                if (eligible && rule != null && rule.useTargetTriangles)
                {
                    fixedTarget = Math.Max(1, Math.Min(count, rule.targetTriangles));
                    fixedContribution = Math.Max(fixedTarget, minimum);
                    plan.fixedTargetIds.Add(row.id);
                    plan.fixedTargetTriangles += fixedTarget;
                    explicitFixedTargets += fixedTarget;
                }
                else if (eligible && (!distribute || IsLocked(options, rule, row.id)))
                {
                    fixedTarget = Math.Max(minimum, DecimateMeshReducer.Target(count, DecimateMeshReducer.Ratio(options, rule)));
                    fixedContribution = fixedTarget;
                    plan.lockedIds.Add(row.id);
                    plan.lockedTriangles += count;
                }
                else if (eligible)
                {
                    float imp = EstimateErrorImportance(row.mesh);
                    if (options.decimateUseSoftFaceProtection &&
                        ReductionRegionProtection.HasFaceExpressionShapes(row.mesh))
                        imp *= 2.0f;
                    free.Add(new AllocationRow
                    {
                        id = row.id,
                        count = count,
                        minimum = Math.Max(1, minimum),
                        importance = imp
                    });
                    plan.adjustable.Add(row.id);
                }
                else if (selected && !protectedMesh && !supported && count > 1)
                {
                    // Selected for decimation but the shared mesh gate rejected it (e.g. a vertex
                    // weighted to a null bone). Its full count joins the fixed load above, so the
                    // existing proportional rule redistributes its share to the adjustable rows.
                    plan.skippedReasons[row.id] = unsupportedReason;
                    plan.unsupportedIds.Add(row.id);
                    plan.unsupportedTriangles += count;
                }
                else if (rule != null && rule.useTargetTriangles)
                {
                    plan.skippedReasons[row.id] = protectedMesh
                        ? "The renderer is protected, so its fixed triangle target cannot be applied."
                        : !selected
                            ? "The renderer is not selected for decimation, so its fixed triangle target cannot be applied."
                            : "The renderer cannot be reduced, so its fixed triangle target cannot be applied.";
                }

                plan.targets[row.id] = fixedTarget;
                if (!plan.adjustable.Contains(row.id)) fixedCount += fixedContribution;
            }

            long freeMinimum = free.Sum(row => (long)row.minimum);
            long fixedMinimum = fixedCount;
            plan.fixedTriangles = fixedCount;
            plan.adjustableSourceTriangles = free.Sum(row => (long)row.count);
            plan.adjustableMinimumTriangles = freeMinimum;
            plan.minimumTriangles = fixedMinimum + freeMinimum;
            plan.requestedTriangles = Math.Max(1, options.decimateTargetTriangles);
            plan.fixedTargetsExceedRequested = explicitFixedTargets > plan.requestedTriangles;

            if (!distribute || free.Count == 0)
            {
                plan.estimatedTriangles = plan.targets.Values.Sum(x => (long)x);
                plan.targetUnreachable = distribute && plan.estimatedTriangles > plan.requestedTriangles;
                return plan;
            }

            long requested = Math.Min(plan.sourceTriangles, plan.requestedTriangles);
            long effectiveTarget = Math.Max(requested, plan.minimumTriangles);
            effectiveTarget = Math.Min(plan.sourceTriangles, effectiveTarget);
            plan.targetUnreachable = effectiveTarget > plan.requestedTriangles;
            long freeBudget = Math.Max(freeMinimum, effectiveTarget - fixedCount);
            freeBudget = Math.Min(free.Sum(row => (long)row.count), freeBudget);
            AllocateFreeRows(free, freeBudget, plan.targets);
            plan.estimatedTriangles = plan.targets.Values.Sum(x => (long)x);
            return plan;
        }

        private static void AllocateFreeRows(List<AllocationRow> rows, long budget,
            Dictionary<string, int> targets)
        {
            if (rows.Count == 0) return;
            long minimum = rows.Sum(row => (long)row.minimum);
            long maximum = rows.Sum(row => (long)row.count);
            budget = Math.Max(minimum, Math.Min(maximum, budget));

            double low = 0.0;
            double high = 1.0 / rows.Min(row => row.importance);
            for (int step = 0; step < 56; step++)
            {
                double mid = (low + high) * 0.5;
                double used = 0.0;
                foreach (var row in rows)
                {
                    double ratio = Math.Max((double)row.minimum / row.count,
                        Math.Min(1.0, mid * row.importance));
                    used += row.count * ratio;
                }
                if (used <= budget) low = mid;
                else high = mid;
            }

            var fractions = new List<(AllocationRow row, double fraction)>();
            long allocated = 0;
            foreach (var row in rows)
            {
                double ratio = Math.Max((double)row.minimum / row.count,
                    Math.Min(1.0, low * row.importance));
                double exact = Math.Max(row.minimum, Math.Min(row.count, row.count * ratio));
                int target = Math.Max(row.minimum, Math.Min(row.count, (int)Math.Floor(exact)));
                targets[row.id] = target;
                allocated += target;
                fractions.Add((row, exact - Math.Floor(exact)));
            }

            long remaining = budget - allocated;
            if (remaining > 0)
            {
                foreach (var entry in fractions.OrderByDescending(x => x.fraction)
                             .ThenBy(x => x.row.id, StringComparer.Ordinal))
                {
                    if (remaining == 0) break;
                    if (targets[entry.row.id] >= entry.row.count) continue;
                    targets[entry.row.id]++;
                    remaining--;
                }
            }
            else if (remaining < 0)
            {
                foreach (var entry in fractions.OrderBy(x => x.fraction)
                             .ThenBy(x => x.row.id, StringComparer.Ordinal))
                {
                    if (remaining == 0) break;
                    if (targets[entry.row.id] <= entry.row.minimum) continue;
                    targets[entry.row.id]--;
                    remaining++;
                }
            }
        }

        internal static Plan Apply(GameObject avatar, OptimizationConfig options, OptimizationReport report = null)
        {
            var plan = Calculate(avatar, options);
            if (plan.targetUnreachable)
            {
                string signature = avatar.GetInstanceID() + ":" + plan.requestedTriangles + ":" + plan.minimumTriangles;
                if (reportedLimits.Add(signature))
                    Debug.LogWarning("[AvatarTransmute] DECIMATE_TARGET_UNREACHABLE: requested " +
                        plan.requestedTriangles + " triangles; the planner's minimum estimate is " +
                        plan.minimumTriangles + " because fixed per-mesh targets, unsupported/Keep renderers, or locked facial regions consume the budget. " +
                        "The reduction report will show the actual per-renderer result.", avatar);
            }
            if (plan.fixedTargetsExceedRequested)
            {
                long fixedTotal = 0;
                foreach (string id in plan.fixedTargetIds)
                    if (plan.targets.TryGetValue(id, out int t)) fixedTotal += t;
                string message = "Fixed per-mesh triangle targets alone total " + fixedTotal +
                    " while the requested avatar target is " + plan.requestedTriangles +
                    ". The fixed targets are honoured and the remaining renderers are reduced to fit.";
                if (report != null) report.Add(OptimizationSeverity.Warning, "DECIMATE_FIXED_TARGETS_EXCEED", "", message);
                Debug.LogWarning("[AvatarTransmute] DECIMATE_FIXED_TARGETS_EXCEED: " + message, avatar);
            }
            foreach (var skipped in plan.skippedReasons)
            {
                Transform target = HierarchyId.Resolve(avatar.transform, skipped.Key);
                string name = target ? target.name : skipped.Key;
                if (report != null) report.Add(OptimizationSeverity.Warning, "DECIMATE_RENDERER_SKIPPED", name, skipped.Value);
                Debug.LogWarning("[AvatarTransmute] DECIMATE_RENDERER_SKIPPED: " + name + " - " +
                    skipped.Value + " Its share of the budget was redistributed to the remaining adjustable renderers.", avatar);
            }
            if (options.meshRules == null) options.meshRules = new List<MeshOptimizationRule>();
            if (options.decimateAutoManagedRendererIds == null) options.decimateAutoManagedRendererIds = new List<string>();
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                string id = HierarchyId.Of(avatar.transform, renderer.transform);
                if (!plan.adjustable.Contains(id)) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh) continue;
                long count = CoreMeshUtility.CountTriangles(mesh);
                if (count < 1) continue;
                var rule = options.meshRules.FirstOrDefault(x => x != null && x.rendererId == id);
                if (rule == null) { rule = new MeshOptimizationRule { rendererId = id }; options.meshRules.Add(rule); }
                rule.useCustomDecimateRatio = true;
                rule.decimateRatio = Mathf.Clamp((float)plan.targets[id] / count, .01f, 1f);
                if (!options.decimateAutoManagedRendererIds.Contains(id)) options.decimateAutoManagedRendererIds.Add(id);
            }
            return plan;
        }
    }
}
