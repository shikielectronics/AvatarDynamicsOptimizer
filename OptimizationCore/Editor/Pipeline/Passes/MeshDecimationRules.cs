using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline.Passes
{
    internal sealed class MeshDecimationTargetRow
    {
        internal Renderer Renderer;
        internal Mesh Source;
        internal string Id;
        internal int Target;
        internal bool[] VertexLocks;
    }

    internal static class MeshDecimationRules
    {
        internal static bool IsAppearanceMode(OptimizationConfig config) =>
            config != null && config.reducePolygons && config.appearanceAwareReduction && !config.decimatePolygons;

        internal static bool IsRatioMode(OptimizationConfig config) =>
            config != null && config.reducePolygons && config.decimatePolygons;

        public static bool IsPerformancePriority(OptimizationConfig config) =>
            config != null && config.decimateUseSoftFaceProtection &&
            config.decimateAllowAdaptiveRelaxation && config.decimateRelaxBlendShapeThreshold &&
            config.decimateSkipCoarseBoundaryDriftReject;

        public static void SetPerformancePriority(OptimizationConfig config, bool on)
        {
            if (config == null) return;
            config.decimateUseSoftFaceProtection = on;
            config.decimateAllowAdaptiveRelaxation = on;
            config.decimateRelaxBlendShapeThreshold = on;
            config.decimateSkipCoarseBoundaryDriftReject = on;
        }

        internal static bool ShouldExecute(OptimizationConfig config)
        {
            if (config == null || !config.reducePolygons) return false;
            if (IsAppearanceMode(config)) return true;
            if (!IsRatioMode(config)) return false;
            return config.decimateAutoAdjust || config.decimateRatio < 0.999f || HasPerMeshRatioSettings(config);
        }

        internal static bool HasPerMeshRatioSettings(OptimizationConfig config)
        {
            if (config?.meshRules == null) return false;
            foreach (var rule in config.meshRules)
            {
                if (rule == null) continue;
                if (rule.useTargetTriangles) return true;
                if (rule.useCustomDecimateRatio && rule.decimateRatio < 0.9999f) return true;
            }
            return false;
        }

        internal static string Id(GameObject root, Renderer renderer) =>
            root && renderer ? HierarchyId.Of(root.transform, renderer.transform) : "";

        internal static bool TryResolveRatioTarget(OptimizationConfig config, GameObject root,
            Renderer renderer, Mesh source, out string id, out int target)
        {
            id = Id(root, renderer);
            target = 0;
            if (!root || !renderer || !source) return false;
            var rule = config.FindRule(id);
            bool selected = DecimateMeshReducer.Selected(config, id);
            if (!selected) return false;
            if (DecimateMeshReducer.Protected(root, renderer, rule, config.decimateSelectedOnly && selected, config))
                return false;

            long before = CoreMeshUtility.CountTriangles(source);
            if (before <= 1) return false;
            if (rule != null && rule.useTargetTriangles)
            {
                target = Mathf.Clamp(rule.targetTriangles, 1, int.MaxValue);
            }
            else
            {
                float ratio = rule != null && rule.useCustomDecimateRatio
                    ? rule.decimateRatio
                    : config.decimateRatio;
                if (ratio >= 0.9999f) return false;
                target = DecimateMeshReducer.Target(before, ratio);
            }

            target = (int)Math.Max(1L, Math.Min(before, (long)target));
            return target < before;
        }

        internal static bool HasExplicitFixedReduction(OptimizationConfig config, GameObject root)
        {
            if (config == null || !root) return false;
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh) continue;
                string id = Id(root, renderer);
                if (!DecimateMeshReducer.Selected(config, id)) continue;
                var rule = config.FindRule(id);
                if (DecimateMeshReducer.Protected(root, renderer, rule, config.decimateSelectedOnly, config))
                    continue;
                long before = CoreMeshUtility.CountTriangles(mesh);
                if (rule != null && rule.useTargetTriangles && rule.targetTriangles < before) return true;
                if (!DecimateTargetPlanner.IsLocked(config, rule, id)) continue;
                float ratio = rule != null && rule.useCustomDecimateRatio ? rule.decimateRatio : config.decimateRatio;
                if (ratio > 0.01f && ratio < 0.9999f && DecimateMeshReducer.Target(before, ratio) < before) return true;
            }
            return false;
        }

        internal static List<MeshDecimationTargetRow> BuildAppearancePlan(OptimizationContext context)
        {
            AppearanceMeshReducer.Validate(context.Config.appearance);
            var rows = new List<MeshDecimationTargetRow>();
            var root = context.WorkingRoot;
            if (!root) return rows;

            var renderers = new List<Renderer>();
            var counts = new List<long>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh) continue;
                renderers.Add(renderer);
                counts.Add(CoreMeshUtility.CountTriangles(mesh));
            }
            if (renderers.Count == 0) return rows;

            var config = context.Config;
            var protectedMeshes = new bool[renderers.Count];
            var importance = new float[renderers.Count];
            var fixedTargets = new int[renderers.Count];
            long fixedFull = 0;
            long fixedTargetTotal = 0;
            for (int i = 0; i < renderers.Count; i++)
            {
                var rule = config.FindRule(Id(root, renderers[i]));
                protectedMeshes[i] = AppearanceMeshReducer.Protected(root, renderers[i], rule, config);
                fixedTargets[i] = -1;
                importance[i] = AppearanceMeshReducer.Importance(renderers[i]);
                if (protectedMeshes[i] || rule == null || !rule.useTargetTriangles) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderers[i]);
                if (!mesh || counts[i] <= 1 ||
                    DecimateMeshReducer.UnsupportedReason(mesh, renderers[i]) != null ||
                    renderers[i].transform.localToWorldMatrix.determinant <= 0f) continue;
                int pinned = (int)Math.Max(1L, Math.Min(counts[i], (long)rule.targetTriangles));
                fixedTargets[i] = pinned;
                fixedFull += counts[i];
                fixedTargetTotal += pinned;
                // The explicit target replaces this mesh's share; the rest still shares the budget.
                protectedMeshes[i] = true;
            }

            int requested = config.appearanceTargetTriangles > 0
                ? config.appearanceTargetTriangles
                : config.decimateTargetTriangles;
            requested = Math.Max(1, requested);
            long adjusted = Math.Max(1L, requested + (fixedFull - fixedTargetTotal));
            int[] targets = AppearanceMeshReducer.Allocate(counts.ToArray(), protectedMeshes, importance,
                (int)Math.Min(int.MaxValue, adjusted));
            for (int i = 0; i < targets.Length; i++)
                if (fixedTargets[i] >= 0) targets[i] = fixedTargets[i];
            for (int i = 0; i < renderers.Count; i++)
            {
                var renderer = renderers[i];
                var source = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!source) continue;
                if (DecimateMeshReducer.UnsupportedReason(source, renderer) != null) continue;
                if (renderer.transform.localToWorldMatrix.determinant <= 0f) continue;
                long before = counts[i];
                int target = (int)Math.Max(1L, Math.Min(before, (long)targets[i]));
                if (target >= before) continue;
                rows.Add(new MeshDecimationTargetRow
                {
                    Renderer = renderer,
                    Source = source,
                    Id = Id(root, renderer),
                    Target = target,
                    VertexLocks = ReductionRegionProtection.BuildVertexLocks(root, renderer, source)
                });
            }
            return rows;
        }

        internal static void ApplyAppearance(OptimizationContext context, MeshDecimationTargetRow row, Mesh reduced)
        {
            if (reduced == null || reduced == row.Source) return;
            bool accepted = false;
            try
            {
                if (context.Config.preserveBlendShapesDuringOptimization && row.Source.blendShapeCount > 0 &&
                    !BlendShapePreservation.Maintained(row.Source, reduced, row.Target, out string reason))
                {
                    context.Report.Add(OptimizationSeverity.Warning, "BLENDSHAPE_PRESERVED",
                        row.Renderer.name, reason);
                    return;
                }
                context.CloneRegistry.RegisterClone(row.Source, reduced);
                CoreAvatarAnalyzer.SetMesh(row.Renderer, reduced);
                accepted = true;
            }
            finally
            {
                if (!accepted) UnityEngine.Object.DestroyImmediate(reduced);
            }
        }
    }
}
