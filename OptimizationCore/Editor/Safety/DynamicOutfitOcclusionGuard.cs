using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety
{
    public static class DynamicOutfitOcclusionGuard
    {
        public static void ApplyToRules(GameObject root, AvatarReferenceGraph graph,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report)
        {
            if (!root || graph == null || rules == null) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r) continue;
                if (!graph.CanRendererBeHiddenOrTransparent(r, out string reason)) continue;

                graph.RegisterDynamicCoverExclusion(r, reason);
                if (!rules.TryGetValue(r, out var rule) || rule == null)
                {
                    rule = new MeshOptimizationRule { rendererId = HierarchyId.Of(root.transform, r.transform) };
                    rules[r] = rule;
                }
                if (rule.occlusionRole == OcclusionRole.Auto || rule.occlusionRole == OcclusionRole.Cover)
                {
                    rule.occlusionRole = OcclusionRole.Exclude;
                    report?.Add(OptimizationSeverity.Info, "DYNAMIC_COVER_EXCLUDED", r.name,
                        $"Excluded from occlusion cover because it is dynamically controlled: {reason}");
                }
            }
        }
    }
}
